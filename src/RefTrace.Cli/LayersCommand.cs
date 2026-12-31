using System.CommandLine;
using RefTrace.Metadata;

namespace RefTrace.Cli;

public static partial class CliApplication
{
    private static void AddLayersCommand(RootCommand root, Option<bool> json, Option<bool> plain,
        TextWriter output, TextWriter error)
    {
        var command = new Command("layers", """
            Inspect namespace and type dependencies from assembly metadata and IL, find cycles, and check layer boundaries.

            Reads one or more managed DLL or EXE files without loading them. Every recorded edge names its declaring type, member, target type, target assembly, and evidence kind (inheritance, interface, field, signature, attribute, local, il-call, il-field, il-type). Compiler-generated state machines and closure classes are attributed to their enclosing declared types.

            Boundary rules use --forbid 'From=>To' with case-sensitive metadata globs (* and ?) matched against both namespace and full metadata type name. Passing --cycles turns detected strongly connected components into an exit-1 policy failure; --types adds type-level cycle detection alongside namespace cycles.
            """);
        var files = new Argument<string[]>("file")
        {
            Description = "One or more managed DLL or EXE files.",
            Arity = ArgumentArity.OneOrMore
        };
        var forbid = new Option<string[]>("--forbid")
        {
            Description = "Forbidden dependency rule 'From=>To' (case-sensitive globs on namespace or metadata type); repeatable.",
            Arity = ArgumentArity.OneOrMore
        };
        var cycles = new Option<bool>("--cycles")
        {
            Description = "Return exit 1 when namespace (or --types) dependency cycles are found."
        };
        var types = new Option<bool>("--types")
        {
            Description = "Also detect type-level dependency cycles within the scanned assemblies."
        };
        var nsFilter = new Option<string>("--namespace")
        {
            Description = "Only inspect source types whose namespace matches this case-sensitive glob."
        };
        command.Arguments.Add(files);
        command.Options.Add(forbid);
        command.Options.Add(cycles);
        command.Options.Add(types);
        command.Options.Add(nsFilter);
        command.SetAction(parse => Execute(parse.GetValue(json), "layers", () =>
        {
            var report = LayersInspector.Read(
                parse.GetValue(files) ?? [],
                parse.GetValue(forbid),
                parse.GetValue(cycles),
                parse.GetValue(types),
                parse.GetValue(nsFilter));
            return (report, report.Passed ? 0 : 1, RenderLayersPlain(report));
        }, output, error, parse.GetValue(plain)));
        root.Subcommands.Add(command);
    }

    private static string RenderLayersPlain(LayersReport report)
    {
        List<string> lines =
        [
            $"Assemblies: {string.Join(", ", report.Assemblies)}; types scanned: {report.TypesScanned}; method bodies scanned: {report.MethodBodiesScanned}.",
            report.Passed
                ? $"PASS: {report.NamespaceDependencies.Count} namespace dependencies; {report.Cycles.Count} cycles; 0 violations."
                : $"FAIL: {report.Violations.Count} violations; {report.Cycles.Count} cycles."
        ];
        foreach (var violation in report.Violations)
        {
            var member = violation.SourceMember is null ? "" : "." + violation.SourceMember;
            lines.Add($"  FAIL [{violation.Rule}]: {violation.SourceType}{member} -> {violation.TargetType} ({violation.Kind})");
        }
        foreach (var cycle in report.Cycles)
            lines.Add($"  cycle [{cycle.Scope}]: {DescribeCycle(cycle)}");
        foreach (var dep in report.NamespaceDependencies)
            lines.Add($"  {DisplayNamespace(dep.SourceNamespace)} -> {DisplayNamespace(dep.TargetNamespace)} ({dep.EdgeCount}: {string.Join(", ", dep.Kinds)})");
        return string.Join(Environment.NewLine, lines);
    }

    // Of more than two only the order of the names is known, not who depends on whom directly.
    internal static string DescribeCycle(DependencyCycle cycle)
        => cycle.Nodes.Count == 2 ? string.Join(" <-> ", cycle.Nodes.Select(DisplayNamespace)) : "each reaches all others: " + string.Join(", ", cycle.Nodes.Select(DisplayNamespace));

    internal static string DisplayNamespace(string ns) => ns.Length == 0 ? "(global)" : ns;
}
