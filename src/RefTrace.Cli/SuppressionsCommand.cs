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
            List every suppression of a solution, what it silences, and whether it can go.

            The forms: #pragma warning disable, [SuppressMessage] and [UnconditionalSuppressMessage] (also as assembly attributes and under a using alias), // ReSharper disable comments, IDs in a NoWarn or MSBuildWarningsAsMessages property and in an item's NoWarn, keys of the repository's rule files that set a rule lower than the shared rule set (the rule files that reach the build from outside the repository) or, where the set does not decide, lower than a warning's default or off, keys for many rules at once, code-style severities and generated_code, and the entries of an accepted-warnings.json.

            What each one silences, by ID and place: one build measures the #pragma, attribute and NoWarn suppressions. The compiler's SARIF log names each warning or error that a #pragma or an attribute silenced, and the same build, with each project's NoWarn emptied down to the SDK's own IDs, reports what NoWarn silenced. --measure also comments out the ReSharper comments and lowered rule keys in a copy of the repository and runs the build and jb there; it takes about as long as `ref warnings` and a second build.

            Classes, and what to do with each:
              dead         silences nothing: remove it.
              fixable      silences findings, gives no reason: fix them, or annotate it.
              unannotated  not measured (a note says why), no reason: annotate it.
              ready        a trigger of its annotation is met: remove it, run the gate.
              refactor     kept until the change its issue or pull request tracks.
              unavoidable  kept until a trigger is met.
              fixture      kept for good: the construct it keeps is input the tests read on purpose.
              new          added, or given a new reason, on this branch: listed first.
            The first four fail; a new one fails only by its class. New is what the working tree adds since its merge base with the default branch (origin/HEAD, else origin/main, origin/master, main or master).

            Fail closed: every suppression counts, also in generated code and in files that no build compiles. What the run did not execute (a file no build compiles, a NoWarn whose Condition does not hold, an analyzer, a step or an #if branch that did not run) is "not measured", never "dead", and fails unless annotated. A warning that the compiler names as suppressed by a #pragma or an attribute that RefTrace did not read fails as `unmatched` at its place. What an analyzer package's DiagnosticSuppressor silences is counted in a note and does not fail.

            Where a suppression belongs: the narrowest scope that holds what it silences.
              one place    #pragma warning disable and restore, or an attribute
              one file     a section [path/File.cs] of the .editorconfig
              a project    NoWarn, for IDs no line of code carries: a package's, NuGet's
              every repo   the shared rule set
            A kept or fixable suppression that reaches further than what it silences gets a line `narrower:` with the form to write instead, annotated as below.

            The annotation, next to the suppression (a trailing comment, the comment lines directly above it, its Justification, the XML comment directly above a NoWarn, or the reason of an accepted line):
              unavoidable until <trigger> [or <trigger>]...: <reason>
              refactor until <issue or pull request URL>: <the change that removes it>
              fixture: <what the tests read in the construct it keeps>
            A trigger is `<package, local tool or sdk> > <version>` (or >=), checked against the versions that the suppression's own projects restored, the tool manifest and the selected SDK; `no <target framework>`, met when no build of the file targets it; or a GitHub issue or pull request URL or a YouTrack issue URL. A refactor names its issue or pull request; without one it counts as no annotation. --online asks the tracker about each: a closed one meets its trigger, and one it does not know makes the annotation none. A fixture takes no trigger: it marks test input that has to keep the construct the suppression silences, such as a message-less [Obsolete] the tests read, and is no way to keep a warning in code that ships.
            """);
        var solution = new Argument<string>("solution") { Arity = ArgumentArity.ZeroOrOne, DefaultValueFactory = _ => ".", Description = ".slnx, .sln or project file, or a folder with one (default: current directory)." };
        var gate = new Option<bool>("--gate") { Description = "Print one line per suppression that fails, then the kept ones, new ones first, in a fixed order." };
        var measure = new Option<bool>("--measure") { Description = "Also measure ReSharper comments and lowered rule keys: comment them out in a copy and run the build and jb there." };
        var online = new Option<bool>("--online") { Description = "Ask GitHub and YouTrack whether the issues and pull requests that annotations name exist and are closed." };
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
    private const string New = "new";

    // One line per class: what it means and what to do next. `ref help suppressions` has the rest.
    private static readonly Dictionary<string, string> Meanings = new(StringComparer.Ordinal)
    {
        [SuppressionsInspector.Dead] = "silences nothing: remove it",
        [SuppressionsInspector.Fixable] = "silences findings and gives no reason to stay: fix them and remove it, or annotate it where it belongs",
        [SuppressionsInspector.Unannotated] = "not measured (a note above says why), and gives no reason to stay: annotate it, or remove it and run the gate",
        [SuppressionsInspector.Ready] = "a trigger of its annotation is met: remove it and run the gate",
        [SuppressionsInspector.Refactor] = "kept until the change that its issue or pull request tracks",
        [SuppressionsInspector.Unavoidable] = "kept until a trigger is met",
        [SuppressionsInspector.Fixture] = "kept for good: the construct it keeps is input the tests read on purpose"
    };

    private const string Grammar = "unavoidable until <trigger>: <reason>   or   refactor until <issue or pull request URL>: <change>   or   fixture: <what the tests read>";

    // The findings a line names before it says how many more there are; --json lists all of them.
    private const int Listed = 10;
    private const int ListedInGate = 5;

    public static string Render(SuppressionsReport report)
    {
        var judged = report.Suppressions.ToArray();
        var measured = judged.Where(row => row.Silences is not null).ToArray();
        var fresh = judged.Where(row => row.New is not null).ToArray();
        var since = report.Base?.Ref ?? "the default branch";
        var sdk = report.GlobalJson is null ? $"SDK {report.SdkVersion}" : $"SDK {report.SdkVersion}, pinned by {report.GlobalJson}";
        List<string> lines =
        [
            $"ref suppressions{(report.Gate ? " --gate" : "")}{(report.Measured ? " --measure" : "")}{(report.Online ? " --online" : "")}  "
                + Path.GetRelativePath(Path.GetDirectoryName(report.Root) ?? report.Root, report.Solution).Replace('\\', '/'),
            $"  measured           {SuppressionsInspector.Plural(measured.Length, "suppression")}, {SuppressionsInspector.Plural(measured.Sum(row => row.Silences ?? 0), "warning or error", "warnings and errors")} silenced",
            $"  dotnet build       {sdk}{(report.Configuration is null ? "" : ", " + report.Configuration)}  ({Time(report.Seconds.Build)})"
        ];
        if (report.Measured)
            lines.Add($"  copy               the build and {report.RiderTool ?? "jb"} without ReSharper comments and lowered rule keys  (build {Time(report.Seconds.Copy)}, Rider {Time(report.Seconds.Rider)})");
        lines.Add(report.Base is { } compared
            ? $"  new since          {compared.Ref} (merge base {compared.Commit[..Math.Min(12, compared.Commit.Length)]}): {(fresh.Length == 0 ? "none" : SuppressionsInspector.Plural(fresh.Length, "suppression"))}"
            : $"  new since          not compared: {report.BaseProblem}");
        lines.Add($"  time               {Time(report.Seconds.Total)} in all");
        lines.AddRange(report.Notes.Select(note => "  " + note));
        var failing = judged.Where(row => row.Fails).ToArray();
        var kept = judged.Where(row => !row.Fails).ToArray();
        if (report.Gate)
        {
            lines.AddRange(failing.Select(row => GateLine(row, "")));
            lines.AddRange(kept.Where(row => row.New is not null).Concat(kept.Where(row => row.New is null)).Select(row => GateLine(row, "kept ")));
            // What each class that the lines above name means, and what to do next.
            var named = judged.Select(row => row.Category).ToHashSet(StringComparer.Ordinal);
            lines.AddRange(SuppressionsInspector.Categories.Where(named.Contains).Select(category => $"{category,-13}{Meanings[category]}"));
            if (fresh.Length != 0) lines.Add($"{New,-13}added or given a new reason since {since}: review it first");
            if (judged.Any(row => row.Category is SuppressionsInspector.Fixable or SuppressionsInspector.Unannotated)) lines.Add($"{"annotate",-13}{Grammar}");
        }
        else
        {
            if (fresh.Length != 0)
            {
                lines.Add("");
                lines.Add($"{New} since {since} ({fresh.Length})  added on this branch, or given a new reason: review these first");
                foreach (var row in fresh) lines.AddRange(Row(row, $"{row.Category}, {(row.New == "added" ? "added" : "new reason")}  "));
            }
            foreach (var category in SuppressionsInspector.Categories)
            {
                var rows = judged.Where(row => row.Category == category && row.New is null).ToArray();
                if (rows.Length == 0) continue;
                lines.Add("");
                lines.Add($"{category} ({rows.Length})  {Meanings[category]}");
                foreach (var row in rows) lines.AddRange(Row(row, ""));
            }
            lines.Add("");
            if (judged.Any(row => row.Category is SuppressionsInspector.Fixable or SuppressionsInspector.Unannotated)) lines.Add($"annotate  {Grammar}");
        }
        lines.Add($"{(report.Gate ? "details      " : "details   ")}ref help suppressions");
        lines.Add("");
        var keptCounts = Counts(kept);
        var newCount = fresh.Length == 0 ? "" : $"; {fresh.Length} new since {since}";
        lines.Add(report.Verdict switch
        {
            "incomplete" => "NO ANSWER  a trigger could not be checked; see the triggers marked failed",
            "fail" => $"FAIL  {SuppressionsInspector.Plural(failing.Length, "suppression")} to remove, fix or annotate: {Counts(failing)}{newCount}",
            _ => "PASS  no suppression to remove, fix or annotate" + (kept.Length == 0 ? "" : $"; {kept.Length} kept: {keptCounts}") + newCount
        });
        return string.Join('\n', lines);
    }

    private static string Counts(IEnumerable<SuppressionRow> rows)
        => string.Join(", ", rows.GroupBy(row => row.Category).OrderBy(group => SuppressionsInspector.Categories.ToList().IndexOf(group.Key))
            .Select(group => $"{group.Count()} {group.Key}"));

    private static IEnumerable<string> Row(SuppressionRow row, string label)
    {
        var silences = row.Silences is > 0 ? $"  silences {row.Silences}:" : "";
        yield return $"  {Place(row)}  {label}{row.Id}  {row.Text}{Annotated(row)}{silences}{(row.Generated ? $"  ({GeneratedNote})" : "")}";
        foreach (var finding in (row.Silenced ?? []).Take(Listed))
            yield return $"    {finding.Code} at {Place(finding.Path, finding.Line)}  {OneLine(finding.Message)}{(finding.Engine == "rider" ? "  (Rider)" : "")}";
        if (row.Silenced is { Count: > Listed } all) yield return $"    and {all.Count - Listed} more; --json lists them all";
        if (row.Narrower is not null) yield return "    narrower: " + row.Narrower;
        // A dead one goes whatever its text says.
        if (row.Problem is not null && row.Category != SuppressionsInspector.Dead) yield return "    " + row.Problem;
    }

    private static string Annotated(SuppressionRow row)
    {
        if (row.Kind is null) return "";
        var triggers = string.Join(" or ", (row.Triggers ?? []).Select(trigger => $"{trigger.Text} ({trigger.State}: {trigger.Detail})"));
        return $"  {AnnotationText(row.Kind, triggers, row.Reason)}";
    }

    // The findings a suppression silences, by ID and place.
    private static string Silenced(SuppressionRow row)
    {
        var all = row.Silenced ?? [];
        return $"silences {all.Count}: " + string.Join(", ", all.Take(ListedInGate).Select(finding => $"{finding.Code} at {Place(finding.Path, finding.Line)}"))
            + (all.Count > ListedInGate ? $" and {all.Count - ListedInGate} more" : "");
    }

    // One line per suppression, for a gate's log: where, its class and ID, what it is, and why.
    private static string GateLine(SuppressionRow row, string prefix)
    {
        var triggers = string.Join(" or ", (row.Triggers ?? []).Select(trigger => $"{trigger.Text} ({trigger.State})"));
        var why = row.Category switch
        {
            SuppressionsInspector.Dead => "silences nothing",
            SuppressionsInspector.Fixable => Silenced(row) + (row.Problem is null ? "" : "; " + row.Problem),
            SuppressionsInspector.Unannotated => row.Problem ?? $"no annotation, and not measured: {row.Unmeasured}",
            SuppressionsInspector.Ready => "met: " + string.Join("; ", (row.Triggers ?? []).Where(trigger => trigger.State == "met").Select(trigger => $"{trigger.Text} ({trigger.Detail})")),
            _ => AnnotationText(row.Kind, triggers, row.Reason) + (row.Silences is > 0 ? "; " + Silenced(row) : "")
        };
        if (row.Narrower is not null) why += "; narrower: " + row.Narrower;
        if (row.Generated) why += "; " + GeneratedNote;
        return $"{Place(row)}: {prefix}{(row.New is null ? "" : "new ")}{row.Category} {row.Id}: {row.Text}  [{why}]";
    }

    private static string Place(SuppressionRow row) => Place(row.Path, row.Line);

    // A fixture has no triggers: `fixture: <reason>`.
    private static string AnnotationText(string? kind, string triggers, string? reason) => triggers.Length == 0 ? $"{kind}: {reason}" : $"{kind} until {triggers}: {reason}";

    // Generated code is marked: a regeneration can write its suppression again.
    private const string GeneratedNote = "generated code: a regeneration can write it again";

    private static string Place(string path, int line) => path.Length == 0 ? "(no file)" : line == 0 ? path : $"{path}:{line.ToString(CultureInfo.InvariantCulture)}";

    private static string OneLine(string message)
    {
        var text = message.Trim();
        var end = text.IndexOfAny(['\r', '\n']);
        return end < 0 ? text : text[..end].TrimEnd() + " …";
    }

    private static string Time(double seconds) => seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
}
