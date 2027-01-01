namespace RefTrace.Metadata;

public sealed record LayerRule(string Pattern, string FromPattern, string ToPattern);

public sealed record LayerEdge(
    string SourceAssembly,
    string SourceNamespace,
    string SourceType,
    string? SourceMember,
    string TargetAssembly,
    string TargetNamespace,
    string TargetType,
    string Kind);

public sealed record NamespaceDependency(
    string SourceNamespace,
    string TargetNamespace,
    int EdgeCount,
    IReadOnlyList<string> Kinds);

public sealed record LayerViolation(
    string Rule,
    string SourceAssembly,
    string SourceNamespace,
    string SourceType,
    string? SourceMember,
    string TargetAssembly,
    string TargetNamespace,
    string TargetType,
    string Kind);

public sealed record DependencyCycle(
    string Scope,
    IReadOnlyList<string> Nodes);

// How the namespaces of the scanned assemblies use each other, without the single edges: what a picture shows.
public sealed record NamespaceGraph(IReadOnlyList<string> Namespaces, IReadOnlyList<NamespaceArrow> Arrows);

public sealed record NamespaceArrow(string From, string To, int EdgeCount, bool IsInCycle);

public sealed record LayersReport(
    IReadOnlyList<string> SourcePaths,
    IReadOnlyList<string> Assemblies,
    int TypesScanned,
    int MethodBodiesScanned,
    bool Passed,
    IReadOnlyList<NamespaceDependency> NamespaceDependencies,
    IReadOnlyList<LayerEdge> Edges,
    IReadOnlyList<DependencyCycle> Cycles,
    IReadOnlyList<LayerViolation> Violations,
    IReadOnlyList<string> Limitations);
