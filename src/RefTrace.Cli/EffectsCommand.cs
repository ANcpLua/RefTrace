using System.CommandLine;
using RefTrace.Metadata;

namespace RefTrace.Cli;

public static partial class CliApplication
{
    private static void AddEffectsCommand(RootCommand root, Option<bool> json, Option<bool> plain,
        TextWriter output, TextWriter error)
    {
        var command = new Command("effects", $"""
            Trace direct and transitive side effects in assembly IL and enforce purity boundaries.

            Reads one or more managed DLL or EXE files without loading them, builds the static call graph across the scanned assemblies, folds async/iterator state machines back onto their declaring methods, and propagates catalogued IL effects with shortest witness call paths.

            Categories: {string.Join(", ", EffectsInspector.Categories)}.

            Passing --forbid <category> (repeatable) returns exit 1 when any scanned method matching --type / --method reaches that category directly or transitively (or directly only with --direct-only).
            """);
        var files = new Argument<string[]>("file")
        {
            Description = "One or more managed DLL or EXE files.",
            Arity = ArgumentArity.OneOrMore
        };
        var type = new Option<string>("--type")
        {
            Description = "Filter reported methods to types matching this case-sensitive metadata glob."
        };
        var method = new Option<string>("--method")
        {
            Description = "Filter reported methods to method names matching this case-sensitive glob."
        };
        var forbid = new Option<string[]>("--forbid")
        {
            Description = "Forbidden effect category; repeatable. Exit 1 if any matching method reaches it.",
            Arity = ArgumentArity.OneOrMore
        };
        var directOnly = new Option<bool>("--direct-only")
        {
            Description = "Only report direct IL effects without propagating across the static call graph."
        };
        command.Arguments.Add(files);
        command.Options.Add(type);
        command.Options.Add(method);
        command.Options.Add(forbid);
        command.Options.Add(directOnly);
        command.SetAction(parse => Execute(parse.GetValue(json), "effects", () =>
        {
            var report = EffectsInspector.Read(
                parse.GetValue(files) ?? [],
                parse.GetValue(type),
                parse.GetValue(method),
                parse.GetValue(forbid),
                parse.GetValue(directOnly));
            return (report, report.Passed ? 0 : 1, RenderEffectsPlain(report));
        }, output, error, parse.GetValue(plain)));
        root.Subcommands.Add(command);
    }

    private static string RenderEffectsPlain(EffectsReport report)
    {
        var impure = report.Methods.Count(m => !m.PureInScannedAssemblies);
        List<string> lines =
        [
            $"Assemblies: {string.Join(", ", report.Assemblies)}; methods: {report.MethodsScanned} ({impure} with catalogued effects); method bodies scanned: {report.MethodBodiesScanned}.",
            report.Passed
                ? $"PASS: {report.Violations.Count} forbidden effect violations."
                : $"FAIL: {report.Violations.Count} forbidden effect violations."
        ];
        foreach (var method in report.Methods.Where(m => !m.PureInScannedAssemblies))
        {
            foreach (var finding in method.Findings)
            {
                var scope = finding.IsDirect ? "direct" : "transitive";
                lines.Add($"  {method.Signature} [{finding.Category}, {scope}]: {string.Join(" -> ", finding.WitnessPath)} ({finding.Evidence.TargetType}.{finding.Evidence.TargetMember})");
            }
        }
        return string.Join(Environment.NewLine, lines);
    }
}
