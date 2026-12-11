using System.CommandLine;
using System.Globalization;
using RefTrace.Build;

namespace RefTrace.Cli;

public static partial class CliApplication
{
    private static void AddSuppressionsCommand(RootCommand root, Option<bool> json,
        TextWriter output, TextWriter error, MachineHost? host)
    {
        // The first line is the overview's; `ref help suppressions` prints all of it.
        var command = new Command("suppressions", """
            Experimental: list every suppression of a solution, what it hides, and whether it can go.

            Experimental until its owner has tried it on real repositories: its output and its JSON can still change.

            The forms: #pragma warning disable, [SuppressMessage] and [UnconditionalSuppressMessage] (also as assembly attributes), // ReSharper disable comments, IDs in a NoWarn property, keys of the repository's .editorconfig and .globalconfig that set a rule lower than the shared rule set (the rule files that reach the build from outside the repository), and the entries of an accepted-warnings.json.

            One build measures what the #pragma, [SuppressMessage] and NoWarn suppressions hide: the compiler's SARIF log names each diagnostic a #pragma or an attribute hides, and the same build, with each project's NoWarn emptied down to the SDK's own IDs, reports what NoWarn hid. --measure also removes the ReSharper comments and lowered rule keys in a copy of the repository and runs the build and jb there; it takes about as long as `ref warnings` and a second build.

            Categories: dead hides no warning or error; fixable hides some and names no reason to stay; unannotated was not measured and names no reason to stay; ready is unavoidable and a trigger of it is met; refactor and unavoidable are kept. The first four fail. Generated code and files that no build of the solution compiles are listed and never fail.

            An annotation, next to the suppression (a trailing comment, the comment lines directly above it, its Justification, the XML comment directly above a NoWarn, or the reason of an accepted line):
              unavoidable until <trigger> [or <trigger>]...: <reason>
              refactor: <the change that removes it>
            A trigger is `<package, local tool or sdk> > <version>` (or >=), checked against the restored packages and the tool manifest; `no <target framework>`, met when no build of the file targets it; or a GitHub or YouTrack issue URL, checked with --online.
            """);
        var solution = new Argument<string>("solution") { Arity = ArgumentArity.ZeroOrOne, DefaultValueFactory = _ => ".", Description = ".slnx, .sln or project file, or a folder with one (default: current directory)." };
        var gate = new Option<bool>("--gate") { Description = "Print one line per suppression that fails, then the kept ones with their category, in a fixed order." };
        var measure = new Option<bool>("--measure") { Description = "Also measure ReSharper comments and lowered rule keys: remove them in a copy and run the build and jb there." };
        var online = new Option<bool>("--online") { Description = "Ask GitHub and YouTrack whether the issues that triggers name are closed." };
        var configuration = new Option<string>("--configuration", "-c") { Description = "Build configuration (default: the projects' own, usually Debug)." };
        command.Arguments.Add(solution);
        command.Options.Add(gate);
        command.Options.Add(measure);
        command.Options.Add(online);
        command.Options.Add(configuration);
        command.SetAction(async (parse, token) =>
        {
            var asJson = parse.GetValue(json);
            try
            {
                var options = new SuppressionsOptions(parse.GetValue(solution)!, parse.GetValue(gate), parse.GetValue(measure),
                    parse.GetValue(online), parse.GetValue(configuration));
                var report = await SuppressionsInspector.RunAsync(options, host ?? new MachineHost(), token).ConfigureAwait(false);
                if (asJson) WriteJson(output, "suppressions", report);
                else await output.WriteAsync((SuppressionsText.Render(report) + "\n").AsMemory(), token).ConfigureAwait(false);
                return report.Verdict switch { "pass" => 0, "fail" => 1, _ => 2 };
            }
            catch (OperationCanceledException exception) { return Error(exception, asJson, output, error, plain: true); }
            catch (Exception exception) when (IsInputError(exception)) { return Error(exception, asJson, output, error, plain: true); }
        });
        root.Subcommands.Add(command);
    }
}

internal static class SuppressionsText
{
    private static readonly Dictionary<string, string> Headings = new(StringComparer.Ordinal)
    {
        [SuppressionsInspector.Dead] = "hide no warning or error: remove them",
        [SuppressionsInspector.Fixable] = "hide warnings or errors and name no reason to stay: fix what they hide and remove them, or annotate them",
        [SuppressionsInspector.Unannotated] = "not measured (a note above says why), and name no reason to stay: annotate them",
        [SuppressionsInspector.Ready] = "unavoidable, and a trigger is met: remove them and run the gate",
        [SuppressionsInspector.Refactor] = "kept until the change they name",
        [SuppressionsInspector.Unavoidable] = "kept until a trigger is met"
    };

    public static string Render(SuppressionsReport report)
    {
        var judged = report.Suppressions.Where(row => row.NotJudged is null).ToArray();
        var measured = judged.Where(row => row.Hides is not null).ToArray();
        var sdk = report.GlobalJson is null ? $"SDK {report.SdkVersion}" : $"SDK {report.SdkVersion}, pinned by {report.GlobalJson}";
        List<string> lines =
        [
            $"ref suppressions{(report.Gate ? " --gate" : "")}{(report.Measured ? " --measure" : "")}{(report.Online ? " --online" : "")}  "
                + Path.GetRelativePath(Path.GetDirectoryName(report.Root) ?? report.Root, report.Solution).Replace('\\', '/'),
            $"  dotnet build       {SuppressionsInspector.Plural(measured.Length, "suppression")} measured, {SuppressionsInspector.Plural(measured.Sum(row => row.Hides ?? 0), "warning or error", "warnings or errors")} hidden  "
                + $"({sdk}{(report.Configuration is null ? "" : ", " + report.Configuration)}, {Time(report.Seconds.Build)})"
        ];
        if (report.Measured)
            lines.Add($"  copy               the build and {report.RiderTool ?? "jb"} without ReSharper comments and lowered rule keys  (build {Time(report.Seconds.Copy)}, Rider {Time(report.Seconds.Rider)})");
        lines.Add($"  time               {Time(report.Seconds.Total)} in all");
        lines.AddRange(report.Notes.Select(note => "  " + note));
        var failing = judged.Where(row => row.Fails).ToArray();
        var kept = judged.Where(row => !row.Fails).ToArray();
        if (report.Gate)
        {
            lines.AddRange(failing.Select(row => GateLine(row, "")));
            lines.AddRange(kept.Select(row => GateLine(row, "kept ")));
            if (report.Suppressions.Count != judged.Length)
                lines.Add($"{SuppressionsInspector.Plural(report.Suppressions.Count - judged.Length, "suppression")} in generated code or in files no build compiles, which do not fail");
        }
        else
        {
            foreach (var category in SuppressionsInspector.Categories)
            {
                var rows = judged.Where(row => row.Category == category).ToArray();
                if (rows.Length == 0) continue;
                lines.Add("");
                lines.Add($"{category} ({rows.Length})  {Headings[category]}");
                foreach (var row in rows) lines.AddRange(Row(row));
            }
            var outside = report.Suppressions.Where(row => row.NotJudged is not null).ToArray();
            if (outside.Length != 0)
            {
                lines.Add("");
                lines.Add($"not judged ({outside.Length})  generated code, or files no build of the solution compiles; they do not fail");
                lines.AddRange(outside.Select(row => $"  {Place(row)}  {row.Id}  {row.Text}  ({row.NotJudged}; {row.Category})"));
            }
        }
        lines.Add("");
        var keptCounts = Counts(kept);
        lines.Add(report.Verdict switch
        {
            "incomplete" => "NO ANSWER  a trigger could not be checked; see the triggers marked failed",
            "fail" => $"FAIL  {SuppressionsInspector.Plural(failing.Length, "suppression")} to remove, fix or annotate: {Counts(failing)}",
            _ => "PASS  no suppression to remove, fix or annotate" + (kept.Length == 0 ? "" : $"; {kept.Length} kept: {keptCounts}")
        });
        return string.Join('\n', lines);
    }

    private static string Counts(IEnumerable<SuppressionRow> rows)
        => string.Join(", ", rows.GroupBy(row => row.Category).OrderBy(group => SuppressionsInspector.Categories.ToList().IndexOf(group.Key))
            .Select(group => $"{group.Count()} {group.Key}"));

    private static IEnumerable<string> Row(SuppressionRow row)
    {
        var hides = row.Hides switch { null => "", 0 => "", var count => $"  hides {count}" };
        yield return $"  {Place(row)}  {row.Id}  {row.Text}{hides}{Annotated(row)}";
        foreach (var finding in row.Hidden ?? [])
            yield return $"    {Place(finding.Path, finding.Line)}  {finding.Level} {finding.Code}  {OneLine(finding.Message)}{(finding.Engine == "rider" ? "  (Rider)" : "")}";
        // A dead one goes whatever its text says.
        if (row.Problem is not null && row.Category != SuppressionsInspector.Dead) yield return "    " + row.Problem;
    }

    private static string Annotated(SuppressionRow row)
    {
        if (row.Kind is null) return "";
        if (row.Kind == Annotation.Refactor) return $"  refactor: {row.Reason}";
        var triggers = string.Join(" or ", (row.Triggers ?? []).Select(trigger => $"{trigger.Text} ({trigger.State}: {trigger.Detail})"));
        return $"  until {triggers}: {row.Reason}";
    }

    // One line per suppression, for a gate's log: where, its category and ID, what it is, and why.
    private static string GateLine(SuppressionRow row, string prefix)
    {
        var why = row.Category switch
        {
            SuppressionsInspector.Dead => "hides no warning or error",
            SuppressionsInspector.Fixable => $"hides {string.Join(", ", (row.Hidden ?? []).Select(finding => $"{finding.Code} at {Place(finding.Path, finding.Line)}"))}",
            SuppressionsInspector.Unannotated => row.Problem ?? $"no annotation, and not measured: {row.Unmeasured}",
            SuppressionsInspector.Ready => "met: " + string.Join("; ", (row.Triggers ?? []).Where(trigger => trigger.State == "met").Select(trigger => $"{trigger.Text} ({trigger.Detail})")),
            SuppressionsInspector.Refactor => "refactor: " + row.Reason,
            _ => "until " + string.Join(" or ", (row.Triggers ?? []).Select(trigger => $"{trigger.Text} ({trigger.State})")) + ": " + row.Reason
        };
        return $"{Place(row)}: {prefix}{row.Category} {row.Id}: {row.Text}  [{why}]";
    }

    private static string Place(SuppressionRow row) => Place(row.Path, row.Line);

    private static string Place(string path, int line) => path.Length == 0 ? "(no file)" : line == 0 ? path : $"{path}:{line.ToString(CultureInfo.InvariantCulture)}";

    private static string OneLine(string message)
    {
        var text = message.Trim();
        var end = text.IndexOfAny(['\r', '\n']);
        return end < 0 ? text : text[..end].TrimEnd() + " …";
    }

    private static string Time(double seconds) => seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
}
