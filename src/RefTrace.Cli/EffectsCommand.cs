using System.CommandLine;
using System.Globalization;
using RefTrace.Metadata;

namespace RefTrace.Cli;

public static partial class CliApplication
{
    private static void AddEffectsCommand(RootCommand root, Option<bool> json, TextWriter output, TextWriter error)
    {
        var command = new Command("effects", $"""
            Say what each method touches: the clock, files, statics, and memory it does not own.

            Reads the compiled IL of one or more managed DLL or EXE files without loading them. Every value is followed back to its owner. Writing to an object the method made itself is no effect; writing through a parameter is mutates-argument, through this outside constructors and init accessors mutates-state, through a static field mutable-static, as is reading a static field that can change. Interface and virtual calls are followed to the scanned implementations, and such a step is marked possible.

            Categories: {string.Join(", ", EffectsInspector.Categories)}.

            --pure forbids every category and --forbid <category> (repeatable) one, for the methods that --type and --method select. A selected method that reaches a forbidden category is printed as <file>(<line>,<column>): error effects-<category>: <path>, the format MSBuild reads from an Exec task, and the exit code is 1.

            --since <old.dll> (repeatable, or a folder) reports only the methods whose effects changed, with what they gained and lost. With --pure or --forbid, only gained effects fail.
            """);
        var files = new Argument<string[]>("file")
        {
            Description = "One or more managed DLL or EXE files.",
            Arity = ArgumentArity.OneOrMore
        };
        var type = new Option<string[]>("--type")
        {
            Description = "Select methods of types matching this case-sensitive metadata glob; repeatable.",
            Arity = ArgumentArity.OneOrMore
        };
        var method = new Option<string>("--method")
        {
            Description = "Select methods whose name matches this case-sensitive glob."
        };
        var pure = new Option<bool>("--pure")
        {
            Description = "Forbid every category. Exit 1 if a selected method has any effect."
        };
        var forbid = new Option<string[]>("--forbid")
        {
            Description = "Forbidden effect category; repeatable. Exit 1 if any selected method reaches it.",
            Arity = ArgumentArity.OneOrMore
        };
        var since = new Option<string[]>("--since")
        {
            Description = "Old build of a scanned assembly, or a folder that holds them; repeatable. Report only what changed.",
            Arity = ArgumentArity.OneOrMore
        };
        var directOnly = new Option<bool>("--direct-only")
        {
            Description = "Only report effects of a method's own instructions, not of the methods it calls."
        };
        command.Arguments.Add(files);
        command.Options.Add(type);
        command.Options.Add(method);
        command.Options.Add(pure);
        command.Options.Add(forbid);
        command.Options.Add(since);
        command.Options.Add(directOnly);
        command.SetAction(parse => Execute(parse.GetValue(json), "effects", () =>
        {
            var report = EffectsInspector.Read(parse.GetValue(files) ?? [], new()
            {
                Types = parse.GetValue(type) ?? [],
                Method = parse.GetValue(method),
                Pure = parse.GetValue(pure),
                Forbidden = parse.GetValue(forbid) ?? [],
                Since = parse.GetValue(since) ?? [],
                DirectOnly = parse.GetValue(directOnly)
            });
            if (report.ForbiddenCategories.Count > 0 && report.DebugAssemblies.Count > 0)
                error.WriteLine($"note: {string.Join(", ", report.DebugAssemblies)} built in Debug (JIT optimizations disabled); run `ref effects` against a Release build for accurate results.");
            return (report, report.Passed ? 0 : 1, EffectsText.Render(report));
        }, output, error, plain: true));
        root.Subcommands.Add(command);
    }
}

// The text of `ref effects`, the same in a terminal and in a pipe: MSBuild reads the violation lines, so they are
// never wrapped or put into a table.
internal static class EffectsText
{
    public static string Render(EffectsReport report)
    {
        List<string> lines = [];
        var isGate = report.ForbiddenCategories.Count > 0;
        string[] summary =
        [
            .. report.Purity.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Assembly}: {p.Methods} methods, {p.PureMethods} pure ({p.PureShare * 100:0.0} %)")),
            .. report.NotRead.Count == 0 ? Array.Empty<string>() : [$"Not read, so what they do is missing here: {string.Join(", ", report.NotRead)}. Name their DLLs too."]
        ];
        var files = report.Assemblies.Zip(report.SourcePaths).ToDictionary(a => a.First, a => a.Second, StringComparer.Ordinal);
        if (isGate) lines.AddRange(report.Violations.Select(v => Violation(v, files[v.Assembly])));
        else if (report.Changes is null)
        {
            // A large assembly has hundreds of lines, so what it touches at all comes first.
            var touched = report.Methods.SelectMany(m => m.Findings).CountBy(f => f.Category).OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key} {c.Value}").ToArray();
            lines.AddRange([.. summary, .. touched.Length == 0 ? Array.Empty<string>() : [$"Methods by what they touch: {string.Join(", ", touched)}", ""]]);
            lines.AddRange(report.Methods.SelectMany(m => m.Findings, (m, f) => $"{m.Signature}: {Finding(f)}"));
            return string.Join(Environment.NewLine, lines);
        }
        if (report.Changes is { } changes) AddChanges(lines, changes);
        if (lines.Count > 0) lines.Add("");
        lines.AddRange(summary);
        if (isGate)
        {
            var forbidden = report.ForbiddenCategories.Count == EffectsInspector.Categories.Count ? "every category" : string.Join(", ", report.ForbiddenCategories);
            var what = report.Changes is null ? "forbidden effects" : "forbidden effects gained";
            lines.Add($"{(report.Passed ? "PASS" : "FAIL")}: {report.Violations.Count} {what} in {report.MethodsScanned} selected methods; forbidden: {forbidden}.");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static void AddChanges(List<string> lines, EffectChanges changes)
    {
        foreach (var method in changes.Methods)
        {
            lines.Add(method.Change == "changed" ? method.Signature : $"{method.Signature} ({method.Change})");
            lines.AddRange(method.Gained.Select(f => $"  + {Finding(f)}"));
            lines.AddRange(method.Lost.Select(f => $"  - {f.Category}"));
        }
        lines.Add($"{changes.Methods.Count(m => m.Gained.Count > 0)} methods gained effects, {changes.Methods.Count(m => m.Lost.Count > 0)} lost some, compared with {string.Join(", ", changes.SourcePaths)}.");
        if (changes.AssembliesWithoutOld.Count > 0) lines.Add($"--since has no old build of {string.Join(", ", changes.AssembliesWithoutOld)}, so every method there counts as added.");
    }

    private static string Finding(MethodEffectFinding finding)
        => finding.Category + Path(finding.WitnessPath, finding.Evidence) + (finding.Location is { } at ? $" [{at.File}:{at.Line}]" : "");

    // Without a PDB the assembly stands where the source line would.
    private static string Violation(EffectViolation violation, string assemblyPath)
    {
        var origin = violation.Location is { } at ? string.Create(CultureInfo.InvariantCulture, $"{at.File}({at.Line},{at.Column})") : assemblyPath + " ";
        return $"{origin}: error effects-{violation.Category}: {violation.Signature} {(violation.IsPossible ? "can have" : "has")} the effect {violation.Category}"
            + Path(violation.WitnessPath, violation.Evidence);
    }

    // " through A.B -> C.D: Reads the clock … (src/Clock.cs:12)": the path starts at the method the line is about.
    private static string Path(IReadOnlyList<string> path, DirectEffect evidence)
        => path.Count == 1 ? ": " + evidence.Reason
            : $" through {string.Join(" -> ", path.Skip(1))}: {evidence.Reason}" + (evidence.Location is { } at ? $" ({at.File}:{at.Line})" : "");
}
