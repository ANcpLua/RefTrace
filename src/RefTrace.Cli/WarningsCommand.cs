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

            jb's cache for a solution is the folder <cache>/inspectcode/<jb version>/<solution name>-<hash>, with a file <solution name>-<hash>.rules beside it. <cache> is the folder that REFTRACE_CACHE names, else ~/Library/Caches/RefTrace (macOS), $XDG_CACHE_HOME/RefTrace or ~/.cache/RefTrace (Linux), %LOCALAPPDATA%\RefTrace\Cache (Windows). <hash> is the first 16 hex digits of the SHA-256 of the solution file's full path. Deleting the folder costs one slower run.
            """);
        var solution = new Argument<string>("solution") { Arity = ArgumentArity.ZeroOrOne, DefaultValueFactory = _ => ".", Description = ".slnx, .sln or project file, or a folder with one (default: current directory)." };
        var files = new Option<string[]>("--files") { Arity = ArgumentArity.OneOrMore, AllowMultipleArgumentsPerToken = true, Description = "Report only these files, for example the ones you changed; relative to the current directory or absolute." };
        var gate = new Option<bool>("--gate") { Description = "Print only what fails, one finding per line in a fixed order; needs jb pinned in the repository's tool manifest." };
        var all = new Option<bool>("--all") { Description = "Also list Rider's suggestions, which never fail." };
        var configuration = new Option<string>("--configuration", "-c") { Description = "Build configuration for both engines (default: the projects' own, usually Debug). Rider reads the solution's bin and obj of this configuration." };
        command.Arguments.Add(solution);
        command.Options.Add(files);
        command.Options.Add(gate);
        command.Options.Add(all);
        command.Options.Add(configuration);
        // The text report is made for agents to read: the terminal view and --plain print the same lines.
        command.SetAction(async (parse, token) =>
        {
            var asJson = parse.GetValue(json);
            try
            {
                var options = new WarningsOptions(parse.GetValue(solution)!, parse.GetValue(files) ?? [],
                    parse.GetValue(gate), parse.GetValue(all), parse.GetValue(configuration));
                var report = await WarningsInspector.RunAsync(options, host ?? new MachineHost(), token).ConfigureAwait(false);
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
        List<string> lines =
        [
            $"ref warnings{(report.Gate ? " --gate" : "")}  {Path.GetRelativePath(Path.GetDirectoryName(report.Root) ?? report.Root, report.Solution).Replace('\\', '/')}",
            $"  dotnet build       {Counts(build.Errors, build.Warnings, null)}  ({sdk}{(build.Configuration is null ? "" : $", {build.Configuration}")}, build {(build.Succeeded ? "succeeded" : "failed")})",
            $"  Rider inspections  {Counts(rider.Errors, rider.Warnings, report.Gate ? null : rider.Suggestions)}  ({rider.Tool}, {jb})",
            $"  settings           Rider: .editorconfig and the team-shared .DotSettings layers, solution-wide analysis off; off: {string.Join(", ", rider.DisabledSettingsLayers)}"
        ];
        if (report.Files is { } files)
            lines.Add($"  files              {string.Join(", ", files)}  ·  built: {string.Join(", ", build.Targets)}");
        lines.AddRange(report.Notes.Select(note => "  " + note));
        if (report.Gate) lines.AddRange(report.Findings.OrderBy(finding => finding.Path, StringComparer.Ordinal).ThenBy(finding => finding.Line)
            .ThenBy(finding => finding.Code, StringComparer.Ordinal).ThenBy(finding => finding.Message, StringComparer.Ordinal).Select(GateLine));
        else Groups(report.Findings, lines);
        lines.Add("");
        lines.Add(report.Verdict == "pass"
            ? "PASS  no warnings or errors" + (report.Suggestions == 0 ? "" : $"; {Plural(report.Suggestions, "suggestion")} listed, which do not fail")
            : $"FAIL  {Counts(report.Errors, report.Warnings, null)}");
        return string.Join('\n', lines);
    }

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
            lines.Add($"{group.Key.Level,-8} {group.Key.Code} ({rows.Sum(finding => finding.Count)})  ·  {group.Key.Source}");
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
