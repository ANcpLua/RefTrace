using System.CommandLine;
using System.Globalization;
using System.Text;
using RefTrace.Core;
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

            --mermaid writes the namespaces of the named files as a Mermaid flowchart instead, ready for a Markdown file or mermaid.live: the number of references on each arrow, and the arrows of a cycle first, thick and red. --depth 2 draws Shop.Domain for all that lies below it.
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
        var mermaid = new Option<bool>("--mermaid")
        {
            Description = "Draw the namespaces of the named files as a Mermaid flowchart."
        };
        var depth = new Option<int?>("--depth")
        {
            Description = "With --mermaid: how many names of a namespace to keep. What lies below is added up."
        };
        var namespacesOnly = new Option<bool>("--namespaces-only")
        {
            Description = "Leave 'edges', each single reference, empty in the JSON report."
        };
        command.Arguments.Add(files);
        command.Options.Add(forbid);
        command.Options.Add(cycles);
        command.Options.Add(types);
        command.Options.Add(nsFilter);
        command.Options.Add(mermaid);
        command.Options.Add(depth);
        command.Options.Add(namespacesOnly);
        command.SetAction(parse => Execute(parse.GetValue(json), "layers", () =>
        {
            if (parse.GetValue(mermaid) && (parse.GetValue(json) || parse.GetValue(cycles) || parse.GetValue(types) || parse.GetValue(forbid) is { Length: > 0 }))
                throw new InspectionException("invalid-argument", "--mermaid only draws. For --json, --forbid, --cycles or --types run ref layers once more without it.");
            if (parse.GetValue(depth) is { } names && (names < 1 || !parse.GetValue(mermaid)))
                throw new InspectionException("invalid-argument", "--depth belongs to --mermaid and is 1 or more: the number of names to keep of each namespace.");
            var report = LayersInspector.Read(
                parse.GetValue(files) ?? [],
                parse.GetValue(forbid),
                parse.GetValue(cycles),
                parse.GetValue(types),
                parse.GetValue(nsFilter));
            if (parse.GetValue(mermaid))
            {
                var graph = LayersInspector.Graph(report, parse.GetValue(depth) ?? int.MaxValue);
                if (graph.Arrows.Count >= MermaidArrowLimit)
                    error.WriteLine($"Mermaid draws fewer than {MermaidArrowLimit} arrows unless it is told otherwise, and here are {graph.Arrows.Count}. --depth or --namespace makes it fewer.");
                return (report, 0, RenderLayersMermaid(graph));
            }
            return (parse.GetValue(namespacesOnly) ? report with { Edges = [] } : report, report.Passed ? 0 : 1, RenderLayersPlain(report));
        }, output, error, parse.GetValue(plain) || parse.GetValue(mermaid)));
        root.Subcommands.Add(command);
    }

    // maxEdges in Mermaid's configuration, which a diagram can't change for itself.
    private const int MermaidArrowLimit = 500;

    internal static string RenderLayersMermaid(NamespaceGraph graph)
    {
        var cyclic = graph.Arrows.Count(static arrow => arrow.IsInCycle);
        return string.Join(Environment.NewLine, [
            "flowchart LR",
            .. graph.Namespaces.Select(static ns => $"    {MermaidId(ns)}[\"{MermaidText(DisplayNamespace(ns))}\"]"),
            .. graph.Arrows.Select(static arrow => $"    {MermaidId(arrow.From)} {(arrow.IsInCycle ? "==>" : "-->")}|{arrow.EdgeCount}| {MermaidId(arrow.To)}"),
            .. cyclic == 0 ? Array.Empty<string>() : [$"    linkStyle {string.Join(',', Enumerable.Range(0, cyclic))} stroke:red,stroke-width:3px"]
        ]);
    }

    // The name itself and no number, so that a new namespace adds its lines to a diff and changes no other. Alone, a name such
    // as `end` would be a keyword.
    private static string MermaidId(string ns)
        => ns.Length == 0 ? "ns" : ns.EnumerateRunes().Aggregate(new StringBuilder("ns."), static (id, rune)
            => rune.IsAscii && (Rune.IsLetterOrDigit(rune) || rune.Value is '.' or '_') ? id.Append(rune) : id.Append(CultureInfo.InvariantCulture, $"_x{rune.Value:X}_")).ToString();

    private static string MermaidText(string text)
        => text.EnumerateRunes().Aggregate(new StringBuilder(), static (label, rune)
            => Rune.IsLetterOrDigit(rune) || rune.Value is '.' or '_' or ' ' or '(' or ')' ? label.Append(rune) : label.Append(CultureInfo.InvariantCulture, $"#{rune.Value};")).ToString();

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
