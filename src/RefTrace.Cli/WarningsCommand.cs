using System.CommandLine;
using RefTrace.Build;

namespace RefTrace.Cli;

public static partial class CliApplication
{
    private static void AddWarningsCommand(RootCommand root, Option<bool> json,
        TextWriter output, TextWriter error, MachineHost? host)
    {
        // The first line is the overview's; `ref help warnings` prints all of it.
        var command = new Command("warnings", """
            List the warnings and errors of the build and of Rider, each with the engine that reports it.

            A warning is listed as a warning also where the solution treats warnings as errors (TreatWarningsAsErrors, WarningsAsErrors and the like), so the build does not stop at the first one and reaches every project. A rule that a rule file sets to error stays an error; fix it and run again, because the projects that reference the failing one are not compiled.

            Rider's suggestions are listed only with --all; without it, and with --gate, none is printed. They never fail.

            A project that the solution lists but does not build is skipped by jb as well, and one that the build compiles but the solution does not list is never inspected by Rider; the header names both. A compiler error that only Rider reports after a build without an error is most likely a jb defect; it still fails.

            With --rider-only the rebuild that lists the build's warnings does not run: the report holds Rider's findings alone and says that the build was not run. It is for a caller whose own build treats warnings as errors and has just succeeded on these files, after which the rebuild can only repeat that result. The solution is still restored and built in place, which finds nothing to do after such a build. When that restore or build fails, the command exits 2 and builds nothing with warnings left as warnings; run it without --rider-only to list the build's findings.

            An ID in a project's NoWarn is hidden from both engines, so no finding has it. The header names these IDs, beyond the ones the .NET SDK sets itself (CS1701, CS1702, IL2121), with their projects and the files that name them. They are no findings and do not fail; remove an entry to see what it hides. The header also gives the wall time of each engine and of the whole run.

            jb's cache for a solution is the folder <cache>/inspectcode/<jb version>/<solution name>-<hash>, with a file <solution name>-<hash>.rules beside it. <cache> is the folder that REFTRACE_CACHE names, else ~/Library/Caches/RefTrace (macOS), $XDG_CACHE_HOME/RefTrace or ~/.cache/RefTrace (Linux), %LOCALAPPDATA%\RefTrace\Cache (Windows). <hash> is the first 16 hex digits of the SHA-256 of the solution file's full path. Deleting the folder costs one slower run.
            """);
        var solution = new Argument<string>("solution") { Arity = ArgumentArity.ZeroOrOne, DefaultValueFactory = _ => ".", Description = ".slnx, .sln or project file, or a folder with one (default: current directory)." };
        var files = new Option<string[]>("--files") { Arity = ArgumentArity.OneOrMore, AllowMultipleArgumentsPerToken = true, Description = "Report only these files, for example the ones you changed; relative to the current directory or absolute." };
        var gate = new Option<bool>("--gate") { Description = "Print only what fails, one finding per line in a fixed order, and no suggestions; needs jb pinned in the repository's tool manifest." };
        var all = new Option<bool>("--all") { Description = "Also list Rider's suggestions, which never fail; without it they are not listed. Not with --gate." };
        var riderOnly = new Option<bool>(WarningsInspector.RiderOnlyOption) { Description = "Run Rider's inspections alone, without the rebuild that lists the build's warnings and errors. For a solution whose own build, with warnings as errors, has just succeeded; the report says that the build was not run." };
        var configuration = new Option<string>("--configuration", "-c") { Description = "Build configuration for both engines (default: the projects' own, usually Debug). Rider reads the solution's bin and obj of this configuration." };
        command.Arguments.Add(solution);
        command.Options.Add(files);
        command.Options.Add(gate);
        command.Options.Add(all);
        command.Options.Add(riderOnly);
        command.Options.Add(configuration);
        // The text report is made for agents to read: the terminal view and --plain print the same lines.
        command.SetAction(async (parse, token) =>
        {
            var asJson = parse.GetValue(json);
            try
            {
                var options = new WarningsOptions(parse.GetValue(solution)!, parse.GetValue(files) ?? [],
                    parse.GetValue(gate), parse.GetValue(all), parse.GetValue(configuration), parse.GetValue(riderOnly));
                var resolvedHost = host is null ? new MachineHost { Progress = error }
                    : host.Progress is null ? host with { Progress = error } : host;
                var report = await WarningsInspector.RunAsync(options, resolvedHost, token).ConfigureAwait(false);
                if (asJson) WriteJson(output, "warnings", report);
                else await output.WriteAsync((WarningsText.Render(report) + "\n").AsMemory(), token).ConfigureAwait(false);
                return report.Verdict == "pass" ? 0 : 1;
            }
            catch (OperationCanceledException exception) { return Error(exception, asJson, output, error, plain: true); }
            catch (Exception exception) when (IsInputError(exception)) { return Error(exception, asJson, output, error, plain: true); }
        });
        root.Subcommands.Add(command);
    }
}

internal static class WarningsText
{
    public static string Render(WarningsReport report)
    {
        var build = report.Build;
        var rider = report.Rider;
        var sdk = build.PinnedSdkVersion is null ? $"SDK {build.SdkVersion}" : $"SDK {build.SdkVersion}, pinned by {build.GlobalJson}";
        var jb = rider.Origin == "tool-manifest" ? $"jb {rider.PinnedVersion} pinned in {rider.Manifest}" : "global jb";
        var built = $"{sdk}{(build.Configuration is null ? "" : $", {build.Configuration}")}";
        // The option that kept the build engine from running. Its line then has no counts, no result and no time
        // of a rebuild: the one build that ran is the build in place, and a report is printed only after it succeeded.
        var notRun = build.NotRun;
        List<string> lines =
        [
            $"ref warnings{(report.Gate ? " --gate" : "")}{(notRun is null ? "" : " " + notRun)}  {Path.GetRelativePath(Path.GetDirectoryName(report.Root) ?? report.Root, report.Solution).Replace('\\', '/')}",
            build is { Succeeded: { } succeeded, Errors: { } errors, Warnings: { } warnings } && report.Seconds.Build is { } rebuild
                ? $"  dotnet build       {Counts(errors, warnings, null)}  ({built}, build {(succeeded ? "succeeded" : "failed")}, {Time(rebuild)})"
                : $"  dotnet build       not run ({notRun}): this report has none of the build's warnings and errors  ({built}, build in place succeeded)",
            $"  Rider inspections  {Counts(rider.Errors, rider.Warnings, report.Gate ? null : rider.Suggestions)}  ({rider.Tool}, {jb}, {Time(report.Seconds.Rider)})",
            $"  settings           Rider: .editorconfig and the team-shared .DotSettings layers, solution-wide analysis off; off: {string.Join(", ", rider.DisabledSettingsLayers)}"
        ];
        if (report.Files is { } files)
            lines.Add($"  files              {string.Join(", ", files)}  ·  built: {string.Join(", ", build.Targets)}");
        lines.Add($"  time               {Time(report.Seconds.Total)} in all: restore {Time(report.Seconds.Restore)}, build in place {Time(report.Seconds.BuildInPlace)}, then {(notRun is null ? "the build and Rider side by side" : "Rider")}");
        lines.AddRange(NoWarn(report));
        lines.AddRange(report.Notes.Select(note => "  " + note));
        if (report.Gate) lines.AddRange(report.Findings.OrderBy(finding => finding.Path, StringComparer.Ordinal).ThenBy(finding => finding.Line)
            .ThenBy(finding => finding.Code, StringComparer.Ordinal).ThenBy(finding => finding.Message, StringComparer.Ordinal).Select(GateLine));
        else Groups(report.Findings, lines);
        lines.Add("");
        // The verdict of a run without the rebuild is Rider's, and says so.
        var judged = notRun is null ? "" : $" from Rider; the build was not run ({notRun})";
        lines.Add(report.Verdict == "pass"
            ? $"PASS  no warnings or errors{judged}" + (report.Suggestions == 0 ? "" : $"; {Plural(report.Suggestions, "suggestion")} listed, which do not fail")
            : $"FAIL  {Counts(report.Errors, report.Warnings, null)}{judged}");
        return string.Join('\n', lines);
    }

    // What NoWarn hides is a statement about the projects' settings, in the header with the other ones: it is
    // no finding, is not counted and has no line of the shape a finding has.
    private static IEnumerable<string> NoWarn(WarningsReport report)
    {
        if (report.NoWarn.Count == 0) yield break;
        yield return "  NoWarn             hides findings with these IDs from the build and from Rider, so this report cannot list them:";
        // IDs that the same projects hide and the same files name share a line. A project that hides an ID only
        // for some of its target frameworks says for which: its findings for the others are listed.
        foreach (var group in report.NoWarn.GroupBy(id => (Projects: string.Join(", ", id.Projects.Select(Shown)), NamedIn: string.Join(", ", id.NamedIn))))
        {
            var ids = group.Select(id => id.Id).ToArray();
            var hiding = group.First().Projects;
            var projects = report.Projects > 1 && hiding.Count == report.Projects && hiding.All(project => project.Frameworks is null)
                ? "every project" : group.Key.Projects;
            // An ID that no file here names reaches NoWarn from outside the solution's folder, or through a
            // property of another name.
            var named = group.Key.NamedIn.Length != 0 ? "named in " + group.Key.NamedIn
                : $"no NoWarn in a project, .props or .targets file here names {(ids.Length == 1 ? "it" : "them")}: an SDK, a package or another property does";
            yield return $"                     {string.Join(", ", ids)} in {projects}; {named}";
        }
    }

    private static string Shown(NoWarnProject project)
        => project.Frameworks is null ? project.Path : $"{project.Path} ({string.Join(", ", project.Frameworks)} only)";

    private static string Time(double seconds) => seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s";

    // One finding per line, for a gate's log: where, what, and who reports it.
    private static string GateLine(WarningFinding finding)
        => $"{Place(finding)}: {finding.Level} {finding.Code}: {OneLine(finding.Message)}{Times(finding)}  [{finding.Where}; {finding.Source}]";

    private static void Groups(IReadOnlyList<WarningFinding> findings, List<string> lines)
    {
        // Findings arrive ordered by level, rule and place; a group keeps that order.
        foreach (var group in findings.GroupBy(finding => (finding.Level, finding.Code, finding.Source)))
        {
            var rows = group.ToArray();
            lines.Add("");
            // A task or a tool of the build can log a message without an ID.
            lines.Add($"{group.Key.Level,-8} {(group.Key.Code.Length == 0 ? "no ID" : group.Key.Code)} ({rows.Sum(finding => finding.Count)})  ·  {group.Key.Source}");
            var width = rows.Max(finding => Place(finding).Length);
            lines.AddRange(rows.Select(finding => $"  {Place(finding).PadRight(width)}  {finding.Where,-13}  {OneLine(finding.Message)}{Times(finding)}"));
            lines.AddRange(rows.Select(finding => finding.Note).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(note => "  " + note));
            lines.AddRange(rows.Select(finding => finding.Help).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(url => "  docs: " + url));
            var categories = rows.Select(finding => finding.RiderCategory).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (categories.Length != 0) lines.Add("  Rider category: " + string.Join(", ", categories));
        }
    }

    private static string Place(WarningFinding finding)
        => finding.Path.Length == 0 ? "(no file)" : finding.Line == 0 ? finding.Path : $"{finding.Path}:{finding.Line}";

    private static string Times(WarningFinding finding) => finding.Count > 1 ? $" ({finding.Count}×)" : "";

    private static string OneLine(string message)
    {
        var text = message.Trim();
        var end = text.IndexOfAny(['\r', '\n']);
        return end < 0 ? text : text[..end].TrimEnd() + " …";
    }

    private static string Counts(int errors, int warnings, int? suggestions)
        => $"{Plural(errors, "error")}, {Plural(warnings, "warning")}" + (suggestions is > 0 ? $", {Plural(suggestions.Value, "suggestion")}" : "");

    private static string Plural(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";
}
