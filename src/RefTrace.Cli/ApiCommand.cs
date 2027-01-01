using System.CommandLine;
using System.Globalization;
using RefTrace.Core;
using RefTrace.Metadata;

namespace RefTrace.Cli;

public static partial class CliApplication
{
    private static void AddApiCommand(RootCommand root, Option<bool> json, Option<bool> plain,
        TextWriter output, TextWriter error, HttpMessageHandler? packageSource)
    {
        var command = new Command("api", "List a NuGet package's public API, or what changed since an older version.");
        var package = new Argument<string>("package") { Description = "Package ID, or the path of a .nupkg file." };
        var version = new Argument<string?>("version") { Arity = ArgumentArity.ZeroOrOne, Description = "Package version (default: the newest listed stable version)." };
        var since = new Option<string>("--since") { Description = "Older version, or older .nupkg file, to compare with: reports added, removed and changed types instead of the full API." };
        var framework = new Option<string>("--framework", "-f") { Description = "Framework folder of the package to read, for example netstandard2.0 (default: the newest .NET)." };
        var type = new Option<string>("--type") { DefaultValueFactory = _ => "*", Description = "Public type metadata-name glob; use + for nested types and `N for generic arity." };
        var prerelease = new Option<bool>("--prerelease") { Description = "Without a version, take the newest listed version even when it is a prerelease." };
        var source = new Option<string>("--source") { DefaultValueFactory = _ => PackageFeed.NuGetOrg, Description = "NuGet V3 service index of the package source." };
        command.Arguments.Add(package);
        command.Arguments.Add(version);
        command.Options.Add(since);
        command.Options.Add(framework);
        command.Options.Add(type);
        command.Options.Add(prerelease);
        command.Options.Add(source);
        // The Markdown listing is this command's text form: the terminal view and --plain print the same document.
        command.SetAction(async (parse, token) =>
        {
            var asJson = parse.GetValue(json);
            try
            {
                using var feed = new PackageFeed(packageSource);
                var reader = new PackageApiReader(feed, parse.GetValue(source)!, parse.GetValue(framework), parse.GetValue(type)!,
                    parse.GetValue(prerelease), token);
                var packageArg = parse.GetValue(package)!;
                var current = await reader.ReadAsync(packageArg, parse.GetValue(version)).ConfigureAwait(false);
                if (parse.GetValue(since) is not { } older)
                {
                    RequireType(parse.GetValue(type)!, current);
                    if (asJson) WriteJson(output, "api", current);
                    else await output.WriteAsync((ApiMarkdown.Render(current) + "\n").AsMemory(), token).ConfigureAwait(false);
                    return 0;
                }
                var olderIsFile = PackageApiReader.IsFile(older);
                var olderPackage = olderIsFile ? older
                    : PackageApiReader.IsFile(packageArg) ? current.Package.Package : packageArg;
                var previous = await reader.ReadAsync(olderPackage, olderIsFile ? null : older).ConfigureAwait(false);
                RequireType(parse.GetValue(type)!, previous, current);
                var changes = new PackageApiChangeReport(previous.Package, current.Package,
                    ApiComparison.Compare(previous.Assemblies, current.Assemblies));
                if (asJson) WriteJson(output, "api-changes", changes);
                else await output.WriteAsync((ApiMarkdown.Render(changes) + "\n").AsMemory(), token).ConfigureAwait(false);
                return 0;
            }
            catch (OperationCanceledException exception) { return Error(exception, asJson, output, error, parse.GetValue(plain)); }
            catch (Exception exception) when (IsInputError(exception)) { return Error(exception, asJson, output, error, parse.GetValue(plain)); }
        });
        root.Subcommands.Add(command);
    }

    private static void RequireType(string pattern, params PackageApiReport[] sides)
    {
        var assemblies = sides.SelectMany(static side => side.Assemblies).ToArray();
        if (pattern != "*" && assemblies.All(static assembly => assembly.Types.IsEmpty))
            throw InspectionException.NoTypeMatches("public type", pattern, [.. assemblies.SelectMany(static assembly => assembly.Forwards)]);
    }
}

// Reads one package version: from a .nupkg file, or from the source by ID. The source's version list is
// fetched once and serves both sides of a comparison.
internal sealed class PackageApiReader(PackageFeed feed, string source, string? framework, string typePattern,
    bool prerelease, CancellationToken token)
{
    private readonly Dictionary<string, IReadOnlyList<PackageRelease>> _releases = new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsFile(string input)
        => input.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)
           || ((input.Contains('/') || input.Contains('\\')) && File.Exists(input));

    internal async Task<PackageApiReport> ReadAsync(string package, string? version)
    {
        PackageFile file;
        if (IsFile(package))
        {
            if (version is not null)
                throw new InspectionException("invalid-argument", "A .nupkg file is one version; leave the version argument out.", package);
            var path = Path.GetFullPath(package);
            file = new(path, await File.ReadAllBytesAsync(path, token).ConfigureAwait(false));
        }
        else
        {
            if (!_releases.TryGetValue(package, out var releases))
                _releases[package] = releases = await feed.ReleasesAsync(source, package, token).ConfigureAwait(false);
            file = await feed.DownloadAsync(PackageFeed.Select(package, releases, version, prerelease), token).ConfigureAwait(false);
        }

        var contents = PackageArchive.Read(file.Bytes, file.Source, framework);
        if (!IsFile(package) && !string.Equals(contents.Id, package, StringComparison.OrdinalIgnoreCase))
            throw new InspectionException("invalid-artifact", $"The downloaded package names itself '{contents.Id}', not '{package}'.", file.Source);

        var assemblies = new List<PackageAssembly>();
        foreach (var entry in contents.Assemblies)
        {
            using var stream = new MemoryStream(entry.Bytes, writable: false);
            try
            {
                var report = AssemblyInspector.Read(stream, entry.Path, typePattern);
                assemblies.Add(new(entry.Path, report.Identity, report.TargetFramework, report.InformationalVersion,
                    report.IsReferenceAssembly, report.Types) { ReferencedBy = entry.ReferencedBy, Forwards = report.Forwards });
            }
            // A native DLL next to the managed ones declares no API.
            catch (Exception exception) when (exception is BadImageFormatException or InspectionException { Code: "unsupported-artifact" })
            {
            }
        }
        if (assemblies.Count == 0)
            throw new InspectionException("unsupported-artifact", $"No DLL in the package's {contents.Framework} folder is a managed assembly.", file.Source);
        return new(new(contents.Id, contents.Version, file.Source, contents.Sha256, contents.Framework, [.. contents.Frameworks])
        {
            Published = file.Published,
            Listed = file.Listed
        }, [.. assemblies]);
    }
}

// The text is meant to be committed: one declaration per line, in ordinal order, with nothing that changes
// between two runs on the same package. A git diff of two listings is then a diff of the API.
internal static class ApiMarkdown
{
    internal static string Render(PackageApiReport report)
    {
        var package = report.Package;
        List<string> lines =
        [
            $"# {package.Package} {package.Version}", "",
            "- Package: " + Describe(package),
            "- Source: " + package.Source,
            "- Declared public and protected API, read from the assemblies' metadata. Types and members are in ordinal order."
        ];
        foreach (var assembly in report.Assemblies)
        {
            lines.AddRange(["", "## " + assembly.Path, "",
                $"Assembly {assembly.Identity.Name}, Version={assembly.Identity.Version}"
                + (assembly.InformationalVersion is null ? "" : $", informational version {assembly.InformationalVersion}")
                + (assembly.IsReferenceAssembly ? ", reference assembly" : "") + $"; {Count(assembly.Types.Length, "type")}."
                + (assembly.Types.IsEmpty && !assembly.Forwards.IsEmpty ? $" It forwards {Count(assembly.Forwards.Length, "type")} to {string.Join(", ", assembly.Forwards.Select(type => type.Assembly).Distinct(StringComparer.Ordinal))}." : "")
                + (assembly.ReferencedBy is null ? "" : $" Referenced through {assembly.ReferencedBy}; a condition there can select another copy.")]);
            foreach (var type in assembly.Types)
            {
                lines.AddRange(["", "### " + Heading(type.Name), "", "```text", ApiText.Declaration(type)]);
                lines.AddRange(type.Members.Select(ApiText.Line));
                lines.AddRange(type.Notes.Select(note => "note: " + note));
                lines.Add("```");
            }
        }
        return string.Join('\n', lines);
    }

    internal static string Render(PackageApiChangeReport report)
    {
        var groups = new[] { ("added", "Added types"), ("removed", "Removed types"), ("changed", "Changed types"), ("moved", "Moved types") };
        var heading = string.Equals(report.Before.Package, report.After.Package, StringComparison.OrdinalIgnoreCase)
            ? $"# {report.After.Package} {report.Before.Version} to {report.After.Version}"
            : $"# {report.Before.Package} {report.Before.Version} to {report.After.Package} {report.After.Version}";
        List<string> lines =
        [
            heading, "",
            "- Before: " + Describe(report.Before),
            "- After: " + Describe(report.After),
            "- Types: " + string.Join(", ", groups.Select(group => $"{report.Types.Count(type => type.Change == group.Item1).ToString(CultureInfo.InvariantCulture)} {group.Item1}")),
            $"- Members: {report.Types.Sum(type => type.Removed.Length)} removed, {report.Types.Sum(type => type.Added.Length)} added. A changed signature counts as one of each."
        ];
        if (report.Types.IsEmpty) lines.AddRange(["", "The declared public API of the two versions is the same in these framework folders."]);
        // What can break a caller comes first.
        foreach (var (change, title) in groups.OrderBy(static group => group.Item1 == "added"))
        {
            var types = report.Types.Where(type => type.Change == change).ToArray();
            if (types.Length == 0) continue;
            lines.AddRange(["", "## " + title]);
            if (change == "moved")
            {
                lines.AddRange(["", "The assembly forwards these to another one, where code that uses them still finds them. Their members are not compared.", ""]);
                lines.AddRange(types.Select(type => $"- {Heading(type.Name)}: {type.MovedTo}"));
                continue;
            }
            foreach (var type in types)
            {
                lines.AddRange(["", "### " + Heading(type.Name), "", "```diff"]);
                if (string.Equals(type.Before, type.After, StringComparison.Ordinal)) lines.Add("  " + type.After);
                else
                {
                    if (type.Before is not null) lines.Add("- " + type.Before);
                    if (type.After is not null) lines.Add("+ " + type.After);
                }
                lines.AddRange(type.Removed.Select(member => "- " + member));
                lines.AddRange(type.Added.Select(member => "+ " + member));
                lines.Add("```");
            }
        }
        return string.Join('\n', lines);
    }

    private static string Describe(PackageIdentity package)
        => $"{package.Package} {package.Version}"
            + (package.Published is null ? "" : ", published " + package.Published)
            + (package.Listed == false ? ", unlisted" : "")
            + $", framework folder {package.Framework}"
            + (package.Frameworks.Length > 1 ? $" (of {string.Join(", ", package.Frameworks)})" : "")
            + ", SHA-256 " + package.Sha256;

    private static string Count(int count, string noun) => $"{count.ToString(CultureInfo.InvariantCulture)} {noun}{(count == 1 ? "" : "s")}";

    // A generic type's metadata name carries a backtick, which would open a code span in a heading.
    private static string Heading(string typeName) => typeName.Replace("`", "\\`", StringComparison.Ordinal);
}
