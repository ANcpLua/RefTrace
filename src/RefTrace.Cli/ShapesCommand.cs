using System.CommandLine;
using RefTrace.Metadata;

namespace RefTrace.Cli;

public static partial class CliApplication
{
    private static void AddShapesCommand(RootCommand root, Option<bool> json, Option<bool> plain,
        TextWriter output, TextWriter error)
    {
        var command = new Command("shapes", $"""
            Inspect mechanical structural shapes, reachability, DI wiring traps, decorator chains, and string-keyed gate calls from assembly metadata and IL.

            Reads one or more managed DLL or EXE files without loading them:
              - unreachable: private/internal methods with IL bodies unreachable from entry points, externally visible APIs, test/initializer attributes, or --entry roots.
              - di-wiring: Add*/TryAdd* lifetime registrations, singleton-to-scoped/transient captive dependencies, and circular constructor graphs.
              - decorators: concrete types implementing a service interface/base, holding it (or a collection of it) in a field, taking it in a constructor, and delegating to it in IL.
              - gates: string literals (ldstr) passed into built-in feature-flag/configuration/AppContext/env gates or custom --gate-call patterns.

            Passing --fail-on <kind> ({string.Join(", ", ShapesInspector.PolicyKinds)}; repeatable) returns exit 1 when matching hazards are found.
            """);
        var files = new Argument<string[]>("file")
        {
            Description = "One or more managed DLL or EXE files.",
            Arity = ArgumentArity.OneOrMore
        };
        var type = new Option<string>("--type")
        {
            Description = "Filter reported unreachable methods, DI checks, decorators, and gates to types matching this case-sensitive metadata glob."
        };
        var entry = new Option<string[]>("--entry")
        {
            Description = "Additional reachability root glob matched against method or type metadata name; repeatable.",
            Arity = ArgumentArity.OneOrMore
        };
        var gateCall = new Option<string[]>("--gate-call")
        {
            Description = "Additional gate method glob 'Namespace.Type.Method' to collect string keys for; repeatable.",
            Arity = ArgumentArity.OneOrMore
        };
        var failOn = new Option<string[]>("--fail-on")
        {
            Description = $"Hazard kind to fail with exit 1 ({string.Join(", ", ShapesInspector.PolicyKinds)}); repeatable.",
            Arity = ArgumentArity.OneOrMore
        };
        command.Arguments.Add(files);
        command.Options.Add(type);
        command.Options.Add(entry);
        command.Options.Add(gateCall);
        command.Options.Add(failOn);
        command.SetAction(parse => Execute(parse.GetValue(json), "shapes", () =>
        {
            var report = ShapesInspector.Read(
                parse.GetValue(files) ?? [],
                parse.GetValue(entry),
                parse.GetValue(gateCall),
                parse.GetValue(failOn),
                parse.GetValue(type));
            return (report, report.Passed ? 0 : 1, RenderShapesPlain(report));
        }, output, error, parse.GetValue(plain)));
        root.Subcommands.Add(command);
    }

    internal const string UnreachableMeans = "Unreachable: not called from the DLLs named here. A project or a test that sees the internals can still call them, so name its DLL too.";

    private static string RenderShapesPlain(ShapesReport report)
    {
        List<string> lines =
        [
            $"Assemblies: {string.Join(", ", report.Assemblies)}; types scanned: {report.TypesScanned}; method bodies scanned: {report.MethodBodiesScanned}.",
            $"{(report.Passed ? "PASS" : "FAIL")}: {report.CaptiveDependencies.Count} captive dependencies; {report.ConstructorCycles.Count} constructor cycles; {report.UnreachableMethods.Count} unreachable methods; {report.Decorators.Count} decorators; {report.Gates.Count} gate calls."
        ];
        if (report.UnreachableMethods.Count > 0) lines.Add(UnreachableMeans);
        foreach (var cap in report.CaptiveDependencies)
            lines.Add($"  captive-dependency: singleton {cap.SingletonImplementation} captures {cap.CapturedLifetime} {cap.CapturedService} ({string.Join(" -> ", cap.Chain)})");
        foreach (var cycle in report.ConstructorCycles)
            lines.Add($"  ctor-cycle: {string.Join(" <-> ", cycle.Nodes)}");
        foreach (var dead in report.UnreachableMethods)
            lines.Add($"  unreachable [{dead.Visibility}]: {dead.Signature}" + (dead.Location is { } at ? $" [{at.File}:{at.Line}]" : ""));
        foreach (var dec in report.Decorators)
            lines.Add($"  {dec.Kind}: {dec.Type} wraps {dec.ServiceType} via {dec.FieldName} (delegates: {string.Join(", ", dec.DelegatedMethods)})");
        foreach (var gate in report.Gates)
            lines.Add($"  gate: {gate.Caller} IL_{gate.IlOffset:x4} -> {gate.GateType}.{gate.GateMethod}(\"{gate.Key}\")");
        return string.Join(Environment.NewLine, lines);
    }
}
