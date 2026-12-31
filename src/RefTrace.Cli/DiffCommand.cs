using System.Collections.Immutable;
using System.CommandLine;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NuGet.Versioning;
using RefTrace.Core;
using RefTrace.Metadata;

namespace RefTrace.Cli;

public static partial class CliApplication
{
    private static void AddDiffCommand(
        RootCommand root,
        Option<bool> json,
        Option<bool> plain,
        TextWriter output,
        TextWriter error,
        TextReader? input,
        bool? isInteractive,
        HttpMessageHandler? packageSource)
    {
        var command = new Command("diff", "Compare two DLL/EXE assemblies, NuGet packages (.nupkg), files, or directories, or two versions of a package: ref diff Serilog 4.3.0 4.4.2. Alias: dif.");
        command.Aliases.Add("dif");
        var oldPath = new Argument<string?>("old")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Old assembly, .nupkg, file, or directory; or the ID of a package."
        };
        var newPath = new Argument<string?>("new")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "New assembly, .nupkg, file, or directory; or the old version of the package."
        };
        var newVersion = new Argument<string?>("version")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "New version of the package (default: the newest listed stable version)."
        };
        var framework = new Option<string>("--framework", "-f")
        {
            Description = "Framework folder to compare inside .nupkg files (default: newest shared folder)."
        };
        var type = new Option<string>("--type")
        {
            DefaultValueFactory = _ => "*",
            Description = "Compare only the types whose metadata name matches this glob. Use + for nested types and `N for generic arity."
        };
        command.Arguments.Add(oldPath);
        command.Arguments.Add(newPath);
        command.Arguments.Add(newVersion);
        command.Options.Add(framework);
        command.Options.Add(type);
        var source = new Option<string>("--source") { DefaultValueFactory = _ => PackageFeed.NuGetOrg, Description = "NuGet V3 service index of the package source." };
        command.Options.Add(source);
        command.SetAction((parse, token) => ExecuteDiffAsync(
            parse.GetValue(json),
            parse.GetValue(plain),
            parse.GetValue(oldPath),
            parse.GetValue(newPath),
            parse.GetValue(newVersion),
            parse.GetValue(source)!,
            packageSource,
            parse.GetValue(framework),
            parse.GetValue(type)!,
            output,
            error,
            input ?? Console.In,
            isInteractive ?? !Console.IsInputRedirected,
            token));
        root.Subcommands.Add(command);
    }

    private static async Task<int> ExecuteDiffAsync(
        bool asJson,
        bool asPlain,
        string? oldArg,
        string? newArg,
        string? newVersion,
        string source,
        HttpMessageHandler? packageSource,
        string? framework,
        string typePattern,
        TextWriter output,
        TextWriter error,
        TextReader input,
        bool interactive,
        CancellationToken token)
    {
        try
        {
            DiffReport report;
            if (DiffRunner.IsPackageWithVersion(oldArg, newArg, newVersion))
            {
                using var feed = new PackageFeed(packageSource);
                report = await DiffRunner.CompareVersionsAsync(feed, source, oldArg!, newArg!, newVersion, framework, typePattern, token).ConfigureAwait(false);
            }
            else
            {
                if (newVersion is not null)
                    throw new InspectionException("invalid-argument", "Three arguments are the ID of a package, its old and its new version: ref diff Serilog 4.3.0 4.4.2.", newVersion);
                var resolved = await DiffInputParser.ResolveArgsAsync(oldArg, newArg, input, error, interactive, token).ConfigureAwait(false);
                report = await DiffRunner.RunAsync(resolved.OldPath, resolved.NewPath, framework, typePattern, resolved.IgnoredInput, token).ConfigureAwait(false);
            }
            if (asJson) WriteJson(output, "diff", report);
            else if (asPlain) await output.WriteLineAsync(DiffText.Render(report).AsMemory(), token).ConfigureAwait(false);
            else TerminalRenderer.Render("diff", report, output);
            return 0;
        }
        catch (OperationCanceledException exception) { return Error(exception, asJson, output, error, asPlain); }
        catch (Exception exception) when (IsInputError(exception)) { return Error(exception, asJson, output, error, asPlain); }
    }
}

internal sealed record DiffResolvedPair(string OldPath, string NewPath, Ward.EquatableArray<string> IgnoredInput);

internal sealed record DiffPasteResult(Ward.EquatableArray<string> Paths, Ward.EquatableArray<string> IgnoredTokens);

internal static class DiffInputParser
{
    internal static DiffPasteResult Parse(string raw, Func<string, bool>? pathExists = null, string? homeDirectory = null)
    {
        var exists = pathExists ?? PathExists;
        var home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var tokens = DiffPathTokenizer.Tokenize(raw).AsSpan();
        var paths = ImmutableArray.CreateBuilder<string>();
        var ignored = ImmutableArray.CreateBuilder<string>();
        var i = 0;
        while (i < tokens.Length)
        {
            var token = tokens[i];
            if (token.WasQuotedOrEscaped)
            {
                var expanded = ExpandHome(token.Value, home);
                if (exists(expanded)) paths.Add(Normalize(expanded));
                else ignored.Add(token.Value);
                i++;
                continue;
            }

            // Try joining adjacent unquoted tokens (longest match first) so unquoted paths with spaces work
            // while unrelated trailing text stays in IgnoredTokens.
            string? matched = null;
            var nextIndex = i + 1;
            var maxEnd = Math.Min(tokens.Length - 1, i + 7);
            for (var end = maxEnd; end >= i; end--)
            {
                var slice = raw[token.Start..tokens[end].End];
                var expanded = ExpandHome(slice, home);
                if (LooksLikePath(slice) && exists(expanded))
                {
                    matched = Normalize(expanded);
                    nextIndex = end + 1;
                    break;
                }
                if (end == i)
                {
                    var trimmed = slice.TrimEnd(',', ';');
                    if (trimmed.Length > 0 && trimmed.Length < slice.Length && LooksLikePath(trimmed))
                    {
                        var trimmedExpanded = ExpandHome(trimmed, home);
                        if (exists(trimmedExpanded))
                        {
                            matched = Normalize(trimmedExpanded);
                            nextIndex = end + 1;
                            break;
                        }
                    }
                }
            }

            if (matched is not null) paths.Add(matched);
            else ignored.Add(token.Value);
            i = nextIndex;
        }

        return new(paths.ToImmutable(), ignored.ToImmutable());
    }

    internal static async Task<DiffResolvedPair> ResolveArgsAsync(
        string? oldArg,
        string? newArg,
        TextReader input,
        TextWriter promptOutput,
        bool interactive,
        CancellationToken token)
    {
        if (oldArg is not null && newArg is not null)
        {
            var first = ResolveExplicit(oldArg);
            var second = ResolveExplicit(newArg);
            return new(first, second, []);
        }

        if (!interactive)
            throw new InspectionException("invalid-argument", "Pass both <old> and <new> paths: ref diff <old> <new> (interactive paste requires a TTY).");

        var ignored = ImmutableArray.CreateBuilder<string>();
        string firstPath;
        if (oldArg is not null)
        {
            firstPath = ResolveExplicit(oldArg);
        }
        else
        {
            await promptOutput.WriteAsync("Paste old and new path: ".AsMemory(), token).ConfigureAwait(false);
            var line = await input.ReadLineAsync(token).ConfigureAwait(false)
                ?? throw new InspectionException("invalid-argument", "No paths entered.");
            var parsed = Parse(line);
            ignored.AddRange(parsed.IgnoredTokens);
            if (parsed.Paths.Length >= 2)
            {
                if (parsed.Paths.Length > 2) ignored.AddRange(parsed.Paths.Skip(2));
                var found = parsed.Paths.AsSpan();
                return new(found[0], found[1], ignored.ToImmutable());
            }
            if (parsed.Paths.Length == 0)
                throw new InspectionException("invalid-argument", "No existing file or directory path found in input.");
            firstPath = parsed.Paths.AsSpan()[0];
        }

        await promptOutput.WriteAsync($"New path (old: {firstPath}): ".AsMemory(), token).ConfigureAwait(false);
        var secondLine = await input.ReadLineAsync(token).ConfigureAwait(false)
            ?? throw new InspectionException("invalid-argument", "No second path entered.");
        var secondParsed = Parse(secondLine);
        ignored.AddRange(secondParsed.IgnoredTokens);
        if (secondParsed.Paths.Length == 0)
            throw new InspectionException("invalid-argument", "No existing file or directory path found for the new side.");
        if (secondParsed.Paths.Length > 1) ignored.AddRange(secondParsed.Paths.Skip(1));
        return new(firstPath, secondParsed.Paths.AsSpan()[0], ignored.ToImmutable());
    }

    private static string ResolveExplicit(string path)
    {
        var expanded = ExpandHome(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (!PathExists(expanded))
            throw new FileNotFoundException($"Path not found: {path}", path);
        return Normalize(expanded);
    }

    private static string ExpandHome(string path, string home)
    {
        if (path == "~") return home;
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            return Path.Combine(home, path[2..]);
        return path;
    }

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    // Avoid matching bare prose words such as "it", "de", or "fr" against .NET satellite culture folders in cwd.
    private static bool LooksLikePath(string candidate)
        => candidate.Contains('/', StringComparison.Ordinal)
           || candidate.Contains('\\', StringComparison.Ordinal)
           || candidate.StartsWith('~')
           || Path.HasExtension(candidate);

    private static string Normalize(string path) => Path.GetFullPath(path);
}

internal static partial class DiffRunner
{
    internal static async Task<DiffReport> RunAsync(
        string oldPath,
        string newPath,
        string? framework,
        string typePattern,
        Ward.EquatableArray<string> ignoredInput,
        CancellationToken token)
    {
        var oldIsDir = Directory.Exists(oldPath);
        var newIsDir = Directory.Exists(newPath);
        if (oldIsDir != newIsDir)
            throw new InspectionException("invalid-argument", $"Cannot diff a directory with a file: '{oldPath}' vs '{newPath}'.");
        if (oldIsDir)
        {
            if (PackageInCache(oldPath) is { } oldPackage && PackageInCache(newPath) is { } newPackage)
                return await RunAsync(oldPackage, newPackage, framework, typePattern, ignoredInput, token).ConfigureAwait(false);
            if (framework is not null)
                throw new InspectionException("invalid-argument", "--framework applies only to .nupkg comparisons.");
            return await CompareDirectoriesAsync(oldPath, newPath, typePattern, ignoredInput, token).ConfigureAwait(false);
        }

        var oldExt = Path.GetExtension(oldPath);
        var newExt = Path.GetExtension(newPath);
        var oldIsAsm = oldExt.Equals(".dll", StringComparison.OrdinalIgnoreCase) || oldExt.Equals(".exe", StringComparison.OrdinalIgnoreCase);
        var newIsAsm = newExt.Equals(".dll", StringComparison.OrdinalIgnoreCase) || newExt.Equals(".exe", StringComparison.OrdinalIgnoreCase);
        var oldIsPkg = oldExt.Equals(".nupkg", StringComparison.OrdinalIgnoreCase);
        var newIsPkg = newExt.Equals(".nupkg", StringComparison.OrdinalIgnoreCase);

        if (oldIsAsm && newIsAsm)
        {
            if (framework is not null)
                throw new InspectionException("invalid-argument", "--framework applies only to .nupkg comparisons.");
            var report = DiffInspector.CompareAssemblies(oldPath, newPath, typePattern);
            return ignoredInput.IsEmpty ? report : report with { IgnoredInput = ignoredInput };
        }

        if (oldIsPkg && newIsPkg)
        {
            return ComparePackages(await ReadPackageAsync(oldPath, token).ConfigureAwait(false), await ReadPackageAsync(newPath, token).ConfigureAwait(false),
                framework, typePattern, ignoredInput, token);
        }

        if (oldIsAsm || newIsAsm || oldIsPkg || newIsPkg)
            throw new InspectionException("invalid-argument", $"Cannot diff different artifact kinds: '{oldPath}' vs '{newPath}'.");

        if (framework is not null)
            throw new InspectionException("invalid-argument", "--framework applies only to .nupkg comparisons.");
        return await RunTextDiffAsync(oldPath, newPath, "file", ignoredInput, token).ConfigureAwait(false);
    }

    // ~/.nuget/packages/serilog/4.3.0 holds the package and, once more, everything in it. NuGet puts .nupkg.metadata beside
    // them, and a build directory that happens to hold a package has no such file.
    private static string? PackageInCache(string directory)
        => File.Exists(Path.Combine(directory, ".nupkg.metadata")) && Directory.GetFiles(directory, "*.nupkg") is [var package] ? package : null;

    // git says of two DLLs only that they differ, so the assemblies that both folders have are compared as well.
    private static async Task<DiffReport> CompareDirectoriesAsync(string oldPath, string newPath, string typePattern, Ward.EquatableArray<string> ignoredInput, CancellationToken token)
    {
        // A server often starts from a link such as current -> v2, and git compares a link by the text in it.
        var (oldRoot, newRoot) = (Target(oldPath), Target(newPath));
        var report = await RunTextDiffAsync(oldRoot, newRoot, "directory", ignoredInput, token).ConfigureAwait(false);
        var notes = ImmutableArray.CreateBuilder<string>();
        if (IsInside(newRoot, oldRoot) || IsInside(oldRoot, newRoot)) notes.Add("One directory lies inside the other, so its own files are listed as well.");
        var (assemblies, status) = CompareAssemblies(
            AssemblyFiles(oldRoot).Intersect(AssemblyFiles(newRoot), StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(name => (name, Read(Path.Combine(oldRoot, name)), Read(Path.Combine(newRoot, name)))),
            typePattern, notes, token);
        var (text, hidden) = WithoutAssemblies(report.TextDiff!, newRoot, [.. assemblies.Where(static assembly => !assembly.IdenticalBytes).Select(static assembly => assembly.Name)]);
        if (hidden != 0) notes.Add($"Not shown: {hidden} .pdb and .xml files of the compared assemblies that differ too.");
        return report with
        {
            Mode = "directory", Before = report.Before with { Path = oldPath }, After = report.After with { Path = newPath }, TextDiff = text,
            Assemblies = assemblies, MethodBodyDiffStatus = status, Notes = [.. report.Notes, .. notes]
        };

        static string Target(string directory) => Directory.ResolveLinkTarget(directory, returnFinalTarget: true)?.FullName ?? directory;
        static bool IsInside(string directory, string other)
            => Path.GetRelativePath(other, directory) is var way && way != "." && !Path.IsPathRooted(way) && way.Split(Path.DirectorySeparatorChar)[0] != "..";
        static Func<DiffAssemblyInput> Read(string file) => () => new(File.ReadAllBytes(file), file, File.GetLastWriteTimeUtc(file).ToString("O"));
    }

    // git has a block for each file. The assemblies that were compared need none. The symbols and the documentation that the
    // compiler wrote beside them are only counted: every build has other symbols, and the documentation can be longer than
    // all the rest.
    private static (string Text, int Hidden) WithoutAssemblies(string text, string root, string[] assemblies)
    {
        var start = $" b/{root.Replace('\\', '/').Trim('/')}/";
        var beside = assemblies.Select(static name => Path.ChangeExtension(name, ".pdb"))
            .Concat(assemblies.Select(static name => Path.ChangeExtension(name, ".xml")).Where(name => IsDocumentation(Path.Combine(root, name)))).ToArray();
        var blocks = FileBlock().Split(text).Where(block => !assemblies.Contains(File(block))).ToArray();
        var shown = blocks.Where(block => !beside.Contains(File(block))).ToArray();
        return (string.Concat(shown).TrimEnd(), blocks.Length - shown.Length);

        // The path in the new directory, and none for a file that only the old one has.
        string? File(string block)
        {
            var header = block.Split('\n')[0].TrimEnd('\r');
            return header.LastIndexOf(start, StringComparison.Ordinal) is >= 0 and var at ? header[(at + start.Length)..] : null;
        }

        static bool IsDocumentation(string path) => System.IO.File.Exists(path) && System.IO.File.ReadLines(path).Take(2).Any(static line => line.Contains("<doc>", StringComparison.Ordinal));
    }

    [GeneratedRegex("^(?=diff --git )", RegexOptions.Multiline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex FileBlock();

    // A link to a file is followed, because its target is what runs. One to a directory isn't, as in git: it can lead
    // back to where it stands.
    private static IEnumerable<string> AssemblyFiles(string root)
        => new FileSystemEnumerable<string>(root, static (ref entry) => entry.ToFullPath(), new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None })
        {
            ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory && PackageArchive.IsAssemblyFile(entry.FileName.ToString()),
            ShouldRecursePredicate = static (ref entry) => !entry.Attributes.HasFlag(FileAttributes.ReparsePoint)
        }.Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'));

    // The pairs are read one after the other: a folder that was published with its runtime holds hundreds of megabytes.
    private static (Ward.EquatableArray<DiffAssemblyResult> Assemblies, string MethodBodyStatus) CompareAssemblies(
        IEnumerable<(string Name, Func<DiffAssemblyInput> Before, Func<DiffAssemblyInput> After)> pairs,
        string typePattern,
        ImmutableArray<string>.Builder notes,
        CancellationToken token)
    {
        var results = ImmutableArray.CreateBuilder<DiffAssemblyResult>();
        var status = "not-applicable";
        var hasType = typePattern == "*";
        foreach (var (name, readBefore, readAfter) in pairs)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var (before, after) = (readBefore(), readAfter());
                // A native DLL has nothing to compare but its bytes, and that they differ stands in the list of files.
                var (wasManaged, isManaged) = (DiffInspector.IsManaged(before.Bytes), DiffInspector.IsManaged(after.Bytes));
                if (wasManaged != isManaged) notes.Add($"{name}: not compared. Only the {(isManaged ? "new" : "old")} one is managed code.");
                if (!wasManaged || !isManaged) continue;
                if (status == "not-applicable") status = DiffInspector.NormalizedIlStatus;
                hasType = hasType || DiffInspector.HasType(before.Bytes, typePattern) || DiffInspector.HasType(after.Bytes, typePattern);
                if (before.Bytes.AsSpan().SequenceEqual(after.Bytes))
                {
                    results.Add(new(name, true, [], [], [], []));
                    continue;
                }
                var pair = DiffInspector.CompareAssemblyPair(before, after, typePattern);
                if (DiffInspector.MethodBodyStatus(pair.Before, pair.After) != DiffInspector.NormalizedIlStatus) status = DiffInspector.NotComparedStatus;
                notes.AddRange(DiffInspector.BuildNotes(pair.Before, pair.After).Concat(pair.Notes).Select(note => $"{name}: {note}"));
                results.Add(pair.Result with { Name = name });
            }
            // A link into nothing, a file that somebody has locked, a damaged one: that is no reason to say nothing of the others.
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BadImageFormatException or InspectionException)
            {
                notes.Add($"{name}: not compared. {exception.Message}");
            }
        }
        if (!hasType) throw InspectionException.NoTypeMatches("compared type", typePattern);
        return (results.ToImmutable(), status);
    }

    private sealed record PackageInput(string Source, byte[] Bytes, string? TimestampUtc);

    private static async Task<PackageInput> ReadPackageAsync(string path, CancellationToken token)
        => new(path, await File.ReadAllBytesAsync(path, token).ConfigureAwait(false), File.GetLastWriteTimeUtc(path).ToString("O"));

    // `Serilog 4.3.0`, also where a directory has the name of the package. Two arguments can be paths, three can't.
    internal static bool IsPackageWithVersion(string? id, string? version, string? newVersion)
        => id?.AsSpan().IndexOfAny('/', '\\') < 0 && NuGetVersion.TryParse(version, out _) && (newVersion is not null || !Path.Exists(version));

    internal static async Task<DiffReport> CompareVersionsAsync(PackageFeed feed, string source, string id, string oldVersion, string? newVersion, string? framework, string typePattern, CancellationToken token)
    {
        var releases = await feed.ReleasesAsync(source, id, token).ConfigureAwait(false);
        return ComparePackages(await DownloadAsync(oldVersion).ConfigureAwait(false), await DownloadAsync(newVersion).ConfigureAwait(false), framework, typePattern, [], token);

        async Task<PackageInput> DownloadAsync(string? version)
        {
            var file = await feed.DownloadAsync(PackageFeed.Select(id, releases, version, prerelease: false), token).ConfigureAwait(false);
            return new(file.Source, file.Bytes, file.Published);
        }
    }

    private static DiffReport ComparePackages(
        PackageInput before,
        PackageInput after,
        string? framework,
        string typePattern,
        Ward.EquatableArray<string> ignoredInput,
        CancellationToken token)
    {
        var ((oldPath, oldBytes, oldTime), (newPath, newBytes, newTime)) = (before, after);
        var oldSnap = PackageArchive.ReadForDiff(oldBytes, oldPath, framework);
        var newSnap = PackageArchive.ReadForDiff(newBytes, newPath, framework);
        var notes = ImmutableArray.CreateBuilder<string>();

        if (framework is null && oldSnap.Frameworks.Count > 0 && newSnap.Frameworks.Count > 0)
        {
            var shared = oldSnap.Frameworks
                .Intersect(newSnap.Frameworks, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (shared is not null)
            {
                if (!string.Equals(oldSnap.SelectedFramework, shared, StringComparison.OrdinalIgnoreCase))
                    oldSnap = PackageArchive.ReadForDiff(oldBytes, oldPath, shared);
                if (!string.Equals(newSnap.SelectedFramework, shared, StringComparison.OrdinalIgnoreCase))
                    newSnap = PackageArchive.ReadForDiff(newBytes, newPath, shared);
            }
            else
            {
                notes.Add($"Packages share no lib/ or ref/ framework folder; comparing {oldSnap.SelectedFramework} vs {newSnap.SelectedFramework}.");
            }
        }

        var beforeSide = new DiffSide(oldPath, "package", oldSnap.Id, oldSnap.Version, null, oldSnap.SelectedFramework, null, oldTime, oldSnap.Sha256);
        var afterSide = new DiffSide(newPath, "package", newSnap.Id, newSnap.Version, null, newSnap.SelectedFramework, null, newTime, newSnap.Sha256);

        var fileChanges = CompareFiles(oldSnap.Files, newSnap.Files);
        var depChanges = CompareDependencies(oldSnap.Dependencies, newSnap.Dependencies);
        var metadataChanges = ComparePackageMetadata(oldSnap, newSnap);

        var oldAssemblies = oldSnap.Assemblies.ToDictionary(PlaceInPackage);
        var newAssemblies = newSnap.Assemblies.ToDictionary(PlaceInPackage);
        var (assemblies, methodBodyStatus) = CompareAssemblies(
            newAssemblies.Where(entry => oldAssemblies.ContainsKey(entry.Key)).Select(entry => (Before: oldAssemblies[entry.Key], After: entry.Value))
                .OrderBy(static pair => pair.After.Path, StringComparer.Ordinal).Select(pair => (pair.After.Path,
                    new Func<DiffAssemblyInput>(() => new(pair.Before.Bytes, $"{oldPath}!/{pair.Before.Path}", oldTime)),
                    new Func<DiffAssemblyInput>(() => new(pair.After.Bytes, $"{newPath}!/{pair.After.Path}", newTime)))),
            typePattern, notes, token);

        var summary = new DiffPackageSummary(
            oldSnap.SelectedFramework,
            newSnap.SelectedFramework,
            [.. oldSnap.Frameworks],
            [.. newSnap.Frameworks],
            metadataChanges,
            fileChanges,
            depChanges,
            OnlyIn(newAssemblies, oldAssemblies),
            OnlyIn(oldAssemblies, newAssemblies));
        return new("package", beforeSide, afterSide, methodBodyStatus, assemblies, summary, IgnoredInput: ignoredInput, Notes: notes.ToImmutable());

        static ImmutableArray<string> OnlyIn(Dictionary<(bool, string), PackageEntry> these, Dictionary<(bool, string), PackageEntry> others)
            => [.. these.Where(entry => !others.ContainsKey(entry.Key) && DiffInspector.IsManaged(entry.Value.Bytes)).Select(static entry => entry.Value.Path).Order(StringComparer.Ordinal)];
    }

    // A framework folder of lib/ or ref/ holds one assembly of a name, and the two packages can differ in the folder.
    // Everywhere else the folder tells two of the same name apart, as in analyzers/dotnet/roslyn5.0/cs and roslyn5.6/cs.
    private static (bool OfFramework, string Name) PlaceInPackage(PackageEntry assembly)
        => assembly.ReferencedBy is not null || assembly.Path.Split('/') is ["lib" or "ref", _, _] ? (true, Path.GetFileName(assembly.Path)) : (false, assembly.Path);

    private static DiffFileChanges CompareFiles(
        IReadOnlyDictionary<string, string> before,
        IReadOnlyDictionary<string, string> after)
    {
        var added = after.Keys.Except(before.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
        var removed = before.Keys.Except(after.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
        var changed = before.Keys.Intersect(after.Keys, StringComparer.Ordinal)
            .Where(path => !string.Equals(before[path], after[path], StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();
        return new(added, removed, changed);
    }

    private static ImmutableArray<DiffDependencyChange> CompareDependencies(
        IReadOnlyList<PackageDiffDependency> before,
        IReadOnlyList<PackageDiffDependency> after)
    {
        var oldMap = before.ToDictionary(d => (d.Framework, d.Id), d => d.Version, DependencyKeyComparer.Instance);
        var newMap = after.ToDictionary(d => (d.Framework, d.Id), d => d.Version, DependencyKeyComparer.Instance);
        var changes = ImmutableArray.CreateBuilder<DiffDependencyChange>();
        foreach (var key in oldMap.Keys.Union(newMap.Keys, DependencyKeyComparer.Instance)
            .OrderBy(k => k.Framework, StringComparer.OrdinalIgnoreCase)
            .ThenBy(k => k.Id, StringComparer.OrdinalIgnoreCase))
        {
            var hasOld = oldMap.TryGetValue(key, out var oldVer);
            var hasNew = newMap.TryGetValue(key, out var newVer);
            if (!hasOld) changes.Add(new(key.Framework, key.Id, "added", null, newVer));
            else if (!hasNew) changes.Add(new(key.Framework, key.Id, "removed", oldVer, null));
            else if (!string.Equals(oldVer, newVer, StringComparison.Ordinal))
                changes.Add(new(key.Framework, key.Id, "changed", oldVer, newVer));
        }
        return changes.ToImmutable();
    }

    private static ImmutableArray<DiffItemChange> ComparePackageMetadata(PackageDiffSnapshot before, PackageDiffSnapshot after)
    {
        var changes = ImmutableArray.CreateBuilder<DiffItemChange>();
        AddFieldChange(changes, "id", before.Id, after.Id);
        AddFieldChange(changes, "version", before.Version, after.Version);
        AddFieldChange(changes, "description", before.Description, after.Description);
        AddFieldChange(changes, "tags", before.Tags, after.Tags);
        return changes.ToImmutable();
    }

    private static void AddFieldChange(ImmutableArray<DiffItemChange>.Builder changes, string field, string? before, string? after)
    {
        if (string.Equals(before, after, StringComparison.Ordinal)) return;
        changes.Add(new("metadata", before is null ? "added" : after is null ? "removed" : "changed", field, before, after));
    }

    private static async Task<DiffReport> RunTextDiffAsync(
        string oldPath,
        string newPath,
        string kind,
        Ward.EquatableArray<string> ignoredInput,
        CancellationToken token)
    {
        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false
        };
        // Without this a name with an umlaut comes in quotes, as octal numbers.
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotePath=false");
        psi.ArgumentList.Add("--no-pager");
        psi.ArgumentList.Add("diff");
        psi.ArgumentList.Add("--no-index");
        psi.ArgumentList.Add("--no-color");
        psi.ArgumentList.Add("--no-ext-diff");
        psi.ArgumentList.Add("--");
        // With backslashes git puts each path in quotes and doubles them.
        psi.ArgumentList.Add(oldPath.Replace(Path.DirectorySeparatorChar, '/'));
        psi.ArgumentList.Add(newPath.Replace(Path.DirectorySeparatorChar, '/'));

        using var process = Process.Start(psi)
            ?? throw new InspectionException("tool-unavailable", "Could not start git for non-.NET diff.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(token);
        var stderrTask = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode is not (0 or 1))
            throw new InspectionException("io-error", string.IsNullOrWhiteSpace(stderr) ? $"git diff --no-index exited {process.ExitCode}." : stderr.Trim());

        var oldSha = kind == "file" ? Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(oldPath, token).ConfigureAwait(false))) : "";
        var newSha = kind == "file" ? Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(newPath, token).ConfigureAwait(false))) : "";
        var before = new DiffSide(oldPath, kind, Path.GetFileName(oldPath), null, null, null, null,
            (kind == "file" ? File.GetLastWriteTimeUtc(oldPath) : Directory.GetLastWriteTimeUtc(oldPath)).ToString("O"), oldSha);
        var after = new DiffSide(newPath, kind, Path.GetFileName(newPath), null, null, null, null,
            (kind == "file" ? File.GetLastWriteTimeUtc(newPath) : Directory.GetLastWriteTimeUtc(newPath)).ToString("O"), newSha);
        return new("text", before, after, "not-applicable", [], TextDiff: stdout.TrimEnd(), IgnoredInput: ignoredInput,
            Notes: ["The text is compared with git diff --no-index."]);
    }

    private sealed class DependencyKeyComparer : IEqualityComparer<(string Framework, string Id)>
    {
        public static readonly DependencyKeyComparer Instance = new();

        public bool Equals((string Framework, string Id) x, (string Framework, string Id) y)
            => string.Equals(x.Framework, y.Framework, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.Id, y.Id, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Framework, string Id) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Framework),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Id));
    }
}

internal static partial class DiffText
{
    public static string Render(DiffReport report)
    {
        var lines = new List<string>
        {
            $"Before: {DescribeSide(report.Before)}",
            $"After:  {DescribeSide(report.After)}"
        };
        if (!report.IgnoredInput.IsEmpty)
            lines.Add($"Ignored input: {string.Join(" ", report.IgnoredInput)}");
        foreach (var note in report.Notes)
            lines.Add($"Note: {note}");

        if (report.Package is { } pkg)
        {
            lines.Add($"Package frameworks: {pkg.BeforeFramework ?? "none"} -> {pkg.AfterFramework ?? "none"}");
            foreach (var meta in pkg.MetadataChanges)
                lines.Add($"  metadata {meta.Change} {meta.Name}: {meta.Before ?? "(none)"} -> {meta.After ?? "(none)"}");
            foreach (var dep in pkg.Dependencies)
                lines.Add($"  dependency [{dep.Framework}] {dep.Change} {dep.Id}: {dep.Before ?? "(none)"} -> {dep.After ?? "(none)"}");
            foreach (var file in pkg.Files.Added) lines.Add($"  file + {file}");
            foreach (var file in pkg.Files.Removed) lines.Add($"  file - {file}");
            foreach (var file in pkg.Files.Changed) lines.Add($"  file ~ {file}");
            foreach (var asm in pkg.AddedAssemblies) lines.Add($"  assembly + {asm}");
            foreach (var asm in pkg.RemovedAssemblies) lines.Add($"  assembly - {asm}");
        }

        // A tool package brings dozens of DLLs along that nobody touched.
        var identical = report.Assemblies.Where(static asm => asm.IdenticalBytes).ToArray();
        if (identical.Length > 0) lines.Add(identical is [var only] ? $"Assembly {only.Name}: identical bytes" : $"{identical.Length} assemblies: identical bytes");
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var asm in report.Assemblies.Where(static asm => !asm.IdenticalBytes))
        {
            var start = lines.Count + 1;
            var shorten = ShortenerFor(asm);
            lines.Add($"Assembly {asm.Name}: {Summary(asm)}");
            foreach (var api in asm.ApiChanges)
            {
                lines.Add($"  api {api.Change} {api.Name}{(api.MovedTo is null ? "" : $" to {api.MovedTo}")}");
                if (api is { Before: { } declared, After: { } now } && declared != now) lines.AddRange([$"    - {declared}", $"    + {now}"]);
                foreach (var member in api.Removed) lines.Add($"    - {member}");
                foreach (var member in api.Added) lines.Add($"    + {member}");
            }
            // What a method touches also changes with a method that it calls, and that one has a line of its own.
            var itself = asm.AddedMethods.Concat(asm.RemovedMethods).Concat(asm.ChangedMethods).Select(static method => method.Split('(')[0]).ToHashSet(StringComparer.Ordinal);
            var own = report.MethodBodyDiffStatus == DiffInspector.NormalizedIlStatus ? asm.EffectChanges.Where(eff => itself.Contains($"{eff.Type}.{eff.Method}")).ToArray() : [.. asm.EffectChanges];
            foreach (var eff in own)
            {
                var deltas = new List<string>(2);
                if (!eff.Gained.IsEmpty) deltas.Add($"+{string.Join(",", eff.Gained)}");
                if (!eff.Lost.IsEmpty) deltas.Add($"-{string.Join(",", eff.Lost)}");
                lines.Add($"  effect {eff.Change} {shorten(eff.Signature)}: {string.Join(' ', deltas)}");
            }
            if (own.Length < asm.EffectChanges.Length) lines.Add($"  effect: {asm.EffectChanges.Length - own.Length} more in members the compiler wrote or methods that did not change themselves; --json lists them");
            foreach (var shape in asm.ShapeChanges)
                lines.Add($"  shape {shape.Kind} {shape.Change}: {shorten(shape.Name)}");
            foreach (var layer in asm.LayerChanges)
                lines.Add($"  layer {layer.Kind} {layer.Change}: {layer.Name}");
            foreach (var method in asm.AddedMethods) lines.Add($"  method + {shorten(method)}");
            foreach (var method in asm.RemovedMethods) lines.Add($"  method - {shorten(method)}");
            foreach (var method in asm.ChangedMethods) lines.Add($"  method ~ {shorten(method)}");
            foreach (var attribute in asm.AttributeChanges)
                lines.Add($"  attribute {attribute.Change} on {attribute.Kind} {shorten(attribute.Name)}: {string.Join(" -> ", new[] { attribute.Before, attribute.After }.OfType<string>())}");
            foreach (var item in asm.TypeChanges.Concat(asm.ResourceChanges))
                lines.Add($"  {item.Kind} {item.Change} {item.Name}: {string.Join(" -> ", new[] { item.Before, item.After }.OfType<string>().Select(static text => text.Length == 0 ? "(none)" : text))}");
            // An analyzer lies in a folder for each Roslyn version, with the same changes in every one.
            if (lines.Count > start && !seen.TryAdd(string.Join('\n', lines[start..]), asm.Name))
            {
                var first = seen[string.Join('\n', lines[start..])];
                lines.RemoveRange(start, lines.Count - start);
                lines.Add($"  the same as in {first}");
            }
        }

        if (report.IsEmpty) lines.Add(report.Assemblies.All(static asm => asm.IdenticalBytes) ? "No differences." : "No differences found, only other bytes.");
        if (!string.IsNullOrEmpty(report.TextDiff)) lines.Add(report.TextDiff);
        return string.Join(Environment.NewLine, lines);
    }

    private static string Summary(DiffAssemblyResult asm)
    {
        (int Count, string What)[] parts =
        [
            (asm.ApiChanges.Length, "API type"), (asm.AddedMethods.Length + asm.RemovedMethods.Length + asm.ChangedMethods.Length, "method"),
            (asm.AttributeChanges.Length, "attribute"), (asm.TypeChanges.Length, "declaration"), (asm.ResourceChanges.Length, "embedded file"),
            (asm.EffectChanges.Length, "effect"), (asm.ShapeChanges.Length, "shape"), (asm.LayerChanges.Length, "layer")
        ];
        return asm.IsEmpty ? "no reported differences" : string.Join(", ", parts.Where(static part => part.Count > 0).Select(static part => $"{part.Count} {part.What}{(part.Count == 1 ? "" : "s")}"));
    }

    // Where two names would read the same without the namespaces, as for a parameter type that moved to another one,
    // both keep them.
    private static Func<string, string> ShortenerFor(DiffAssemblyResult asm)
    {
        IEnumerable<string> names =
        [
            .. asm.EffectChanges.Select(static effect => effect.Signature), .. asm.ShapeChanges.Select(static shape => shape.Name),
            .. asm.AddedMethods, .. asm.RemovedMethods, .. asm.ChangedMethods, .. asm.AttributeChanges.Select(static attribute => attribute.Name)
        ];
        var ambiguous = names.Distinct(StringComparer.Ordinal).GroupBy(ShortenParameters, StringComparer.Ordinal)
            .Where(static same => same.Skip(1).Any()).Select(static same => same.Key).ToHashSet(StringComparer.Ordinal);
        return name => ShortenParameters(name) is var brief && ambiguous.Contains(brief) ? name : brief;
    }

    // Strips namespace prefixes from parameter types for compact terminal output; JSON keeps full metadata names.
    internal static string ShortenParameters(string signature)
    {
        var open = signature.IndexOf('(');
        var close = signature.LastIndexOf(')');
        if (open < 0 || close <= open + 1) return signature;
        var parameters = NamespacePrefix().Replace(signature[(open + 1)..close], "");
        // A generic method is written as M(<1>:!!0), and here as a generic type is: M`1(!!0).
        return parameters is ['<', var arity, '>', ':', .. var rest] ? $"{signature[..open]}`{arity}({rest}{signature[close..]}" : signature[..(open + 1)] + parameters + signature[close..];
    }

    [GeneratedRegex(@"\b(?:[A-Za-z_][A-Za-z0-9_]*\.)+(?=[A-Za-z_][A-Za-z0-9_`]*)", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex NamespacePrefix();

    internal static string DescribeSide(DiffSide side)
    {
        var parts = new List<string> { side.Path };
        if (side.Version is not null) parts.Add($"v{side.Version}");
        if (side.TargetFramework is not null) parts.Add(side.TargetFramework);
        if (side.IsDebugBuild.HasValue) parts.Add(side.IsDebugBuild.Value ? "Debug" : "Release");
        if (side.TimestampUtc is not null) parts.Add(side.TimestampUtc);
        if (!string.IsNullOrEmpty(side.Sha256)) parts.Add($"sha256:{side.Sha256[..Math.Min(12, side.Sha256.Length)]}");
        return string.Join(" | ", parts);
    }
}
