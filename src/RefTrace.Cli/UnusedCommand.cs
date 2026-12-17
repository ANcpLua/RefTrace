using System.CommandLine;
using System.Globalization;
using RefTrace.Build;

namespace RefTrace.Cli;

public static partial class CliApplication
{
    private static void AddUnusedCommand(RootCommand root, Option<bool> json,
        TextWriter output, TextWriter error, MachineHost? host)
    {
        // The first line is the overview's; `ref help unused` prints all of it.
        var command = new Command("unused", """
            Find dead, over-scoped, helper fan-out, and SDK/transitive bloated NuGet dependencies across a solution.

            Inspects existing restore (project.assets.json) and build outputs without loading target assemblies or using Roslyn; pass --build to run dotnet build first.

            Findings:
              unused-package       Direct <PackageReference> with 0 IL/attribute/conditional-attribute usages and no active analyzer, build, contentFiles, native/runtime-only, packable, or transitive-pin role.
              unused-cpm-version   <PackageVersion> in Directory.Packages.props referenced by 0 projects (and not an active transitive pin when CentralPackageTransitivePinningEnabled is true).
              over-scoped-package  Shared Directory.Build.props <PackageReference> injected into N projects where fewer than N actually use it.
              fan-out-bloat        Non-PrivateAssets="all" <PackageReference> in a non-packable helper library whose callers in that library are only reached by 1 of K downstream projects.
              sdk-profile-bloat    Broad SDK profile (such as TestingExtensionsProfile=AllMicrosoft) injecting optional testing extensions into every test project.
              transitive-bloat     Telemetry (Application Insights / MTP telemetry), Fakes, or OS-specific transitive packages on a platform-neutral target (fails); older-TFM transitive assets (advisory).

            Compile-time-stripped [Conditional] attribute packages (such as JetBrains.Annotations) are verified against the project's compiled C# source files using metadata + lexical scanning. Uncertain or non-IL packages (analyzers, build/buildTransitive targets, native/runtime-only bindings, packable dependencies, transitive pins) are classified transparently and never reported as false-positive unused.
            """);

        var solution = new Argument<string>("solution")
        {
            Arity = ArgumentArity.ZeroOrOne,
            DefaultValueFactory = _ => ".",
            Description = ".slnx, .sln or project file, or a folder with one (default: current directory)."
        };
        var gate = new Option<bool>("--gate")
        {
            Description = "Print one deterministic line per failing finding in a fixed order for CI gates."
        };
        var configuration = new Option<string>("--configuration", "-c")
        {
            Description = "Build configuration whose outputs are inspected (default: the projects' own, usually Debug)."
        };
        var framework = new Option<string>("--framework", "-f")
        {
            Description = "Only inspect projects/targets matching this target framework (for example net11.0)."
        };
        var build = new Option<bool>("--build")
        {
            Description = "Run dotnet build on the target before inspecting. Without --build, inspection is read-only."
        };

        command.Arguments.Add(solution);
        command.Options.Add(gate);
        command.Options.Add(configuration);
        command.Options.Add(framework);
        command.Options.Add(build);

        // The text report is designed for agents and terminals alike: default and --plain print the same lines.
        command.SetAction(async (parse, token) =>
        {
            var asJson = parse.GetValue(json);
            try
            {
                var options = new UnusedOptions(
                    parse.GetValue(solution)!,
                    parse.GetValue(gate),
                    parse.GetValue(configuration),
                    parse.GetValue(framework),
                    parse.GetValue(build));
                var report = await UnusedInspector.RunAsync(options, host ?? new MachineHost(), token).ConfigureAwait(false);
                if (asJson) WriteJson(output, "unused", report);
                else await output.WriteAsync((UnusedText.Render(report) + "\n").AsMemory(), token).ConfigureAwait(false);
                return report.Verdict == "pass" ? 0 : 1;
            }
            catch (OperationCanceledException exception) { return Error(exception, asJson, output, error, plain: true); }
            catch (Exception exception) when (IsInputError(exception)) { return Error(exception, asJson, output, error, plain: true); }
        });

        root.Subcommands.Add(command);
    }
}

internal static class UnusedText
{
    public static string Render(UnusedReport report)
    {
        var shownTarget = Path.GetRelativePath(Path.GetDirectoryName(report.Root) ?? report.Root, report.Solution).Replace('\\', '/');
        var configPart = report.Configuration is null ? "" : $", {report.Configuration}";
        var frameworkPart = report.Framework is null ? "" : $", {report.Framework}";
        var failing = report.Findings.Where(f => f.Fails).ToArray();
        var advisory = report.Findings.Where(f => !f.Fails).ToArray();

        List<string> lines =
        [
            $"ref unused{(report.Gate ? " --gate" : "")}  {shownTarget}",
            $"  inspected          {Plural(report.ProjectsInspected, "project")}{configPart}{frameworkPart}",
            $"  findings           {failing.Length} failing, {advisory.Length} advisory; {Plural(report.Counts.ClassifiedNonCode, "non-IL package")} classified; {Plural(report.SdkInjected.Count, "SDK-injected package")}"
        ];
        lines.AddRange(report.Notes.Select(note => "  note: " + note));

        if (report.Gate)
        {
            foreach (var finding in failing)
                lines.Add(GateLine(finding));
            lines.Add("");
            lines.Add(report.Verdict == "pass"
                ? "PASS  no dead, over-scoped, fan-out, or actionable bloated dependencies"
                : $"FAIL  {Plural(failing.Length, "finding")}: {CategorySummary(failing)}");
            return string.Join('\n', lines);
        }

        foreach (var category in UnusedInspector.Categories)
        {
            var rows = failing.Where(f => f.Category == category).ToArray();
            if (rows.Length == 0) continue;
            lines.Add("");
            lines.Add($"{category} ({rows.Length})");
            foreach (var row in rows)
                lines.AddRange(DetailRows(row));
        }

        if (advisory.Length > 0)
        {
            lines.Add("");
            lines.Add($"advisory transitive bloat ({advisory.Length})  does not fail --gate");
            foreach (var row in advisory)
                lines.AddRange(DetailRows(row));
        }

        if (report.SdkInjected.Count > 0)
        {
            lines.Add("");
            lines.Add($"sdk-injected packages ({report.SdkInjected.Count})  not declared in any project file");
            foreach (var group in report.SdkInjected.GroupBy(item => item.SdkSource, StringComparer.Ordinal))
            {
                var packages = group.Select(item => $"{item.Package}/{item.Version}").ToArray();
                var projectCount = group.SelectMany(item => item.Projects).Distinct(StringComparer.Ordinal).Count();
                lines.Add($"  {group.Key} ({Plural(packages.Length, "package")} across {Plural(projectCount, "project")}): {string.Join(", ", packages)}");
            }
        }

        if (report.Classified.Count > 0)
        {
            lines.Add("");
            var grouped = report.Classified
                .GroupBy(item => item.Classification, StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => $"{group.Count()} {group.Key}");
            lines.Add($"classified non-IL packages ({report.Classified.Count}): {string.Join(", ", grouped)}  (--json lists every package and its evidence)");
        }

        lines.Add("");
        lines.Add(report.Verdict == "pass"
            ? "PASS  no dead, over-scoped, fan-out, or actionable bloated dependencies"
                + (advisory.Length == 0 ? "" : $"; {Plural(advisory.Length, "advisory older-TFM transitive")} listed")
            : $"FAIL  {Plural(failing.Length, "finding")}: {CategorySummary(failing)}");
        return string.Join('\n', lines);
    }

    private static IEnumerable<string> DetailRows(UnusedFinding row)
    {
        var label = string.IsNullOrEmpty(row.Version) ? row.Package : $"{row.Package}/{row.Version}";
        yield return $"  {Place(row.Path, row.Line)}  {label}  {row.Summary}";
        if (row.Reason is not null) yield return $"    evidence: {row.Reason}";
        if (row.UsedBy is { Count: > 0 }) yield return $"    used by ({row.UsedCount}/{row.TotalCount}): {string.Join(", ", row.UsedBy)}";
        if (row.UnusedBy is { Count: > 0 }) yield return $"    unused/leaked in: {string.Join(", ", row.UnusedBy)}";
        if (row.LibraryTypes is { Count: > 0 }) yield return $"    library types: {string.Join(", ", row.LibraryTypes.Take(8))}{(row.LibraryTypes.Count > 8 ? $" (+{row.LibraryTypes.Count - 8} more)" : "")}";
        if (row.LeakedPackages is { Count: > 0 }) yield return $"    leaked packages: {string.Join(", ", row.LeakedPackages)}";
        if (row.InjectedPackages is { Count: > 0 }) yield return $"    injected: {string.Join(", ", row.InjectedPackages)}";
        if (row.WhyPath is { Count: > 0 }) yield return $"    why: {string.Join(" -> ", row.WhyPath)}";
        if (row.Projects is { Count: > 1 }) yield return $"    projects ({row.Projects.Count}): {string.Join(", ", row.Projects)}";
        if (row.DynamicLoadingNote is not null) yield return $"    caution: {row.DynamicLoadingNote}";
        if (row.Recommendation is not null) yield return $"    action: {row.Recommendation}";
    }

    private static string GateLine(UnusedFinding row)
    {
        var label = string.IsNullOrEmpty(row.Version) ? row.Package : $"{row.Package}/{row.Version}";
        List<string> details = [];
        if (row.UsedCount is { } used && row.TotalCount is { } total) details.Add($"{used}/{total}");
        if (row.BloatKind is not null) details.Add(row.BloatKind);
        if (row.AssetFramework is not null) details.Add(row.AssetFramework);
        if (row.WhyPath is { Count: > 0 }) details.Add("why: " + string.Join(" -> ", row.WhyPath));
        else if (row.LeakedPackages is { Count: > 0 }) details.Add("leaks: " + string.Join(", ", row.LeakedPackages));
        else if (row.UsedBy is { Count: > 0 }) details.Add("used by: " + string.Join(", ", row.UsedBy));
        else if (row.Reason is not null) details.Add(row.Reason);
        var bracket = details.Count == 0 ? "" : $"  [{string.Join("; ", details)}]";
        return $"{Place(row.Path, row.Line)}: {row.Category} {label}: {row.Summary}{bracket}";
    }

    private static string Place(string path, int line)
        => string.IsNullOrEmpty(path) ? "(no file)" : line <= 0 ? path : $"{path}:{line.ToString(CultureInfo.InvariantCulture)}";

    private static string CategorySummary(IEnumerable<UnusedFinding> findings)
        => string.Join(", ", findings.GroupBy(f => f.Category, StringComparer.Ordinal)
            .OrderBy(g => UnusedInspector.Categories.ToList().IndexOf(g.Key))
            .Select(g => $"{g.Count()} {g.Key}"));

    private static string Plural(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";
}
