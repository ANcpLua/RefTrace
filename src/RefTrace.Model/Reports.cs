using System.Collections.Immutable;

namespace RefTrace.Core;

[Fprog.FunctionalCore]
public sealed class DependencyNode(
    string id,
    string version,
    string kind,
    string? projectPath,
    ImmutableArray<string> compileAssets,
    ImmutableArray<string> runtimeAssets,
    ImmutableArray<string>? analyzerAssets = null)
{
    public string Id { get; } = id;
    public string Version { get; } = version;
    public string Kind { get; } = kind;
    public string? ProjectPath { get; } = projectPath;
    public ImmutableArray<string> CompileAssets { get; } = compileAssets;
    public ImmutableArray<string> RuntimeAssets { get; } = runtimeAssets;
    public ImmutableArray<string>? AnalyzerAssets { get; } = analyzerAssets;
}

[Fprog.FunctionalCore]
public sealed record DependencyEdge(string From, string To, string RequestedVersion);

[Fprog.FunctionalCore]
public sealed class DependencyGraph(
    string sourcePath,
    string projectPath,
    string target,
    string framework,
    string? runtimeIdentifier,
    string rootId,
    ImmutableArray<DependencyNode> nodes,
    ImmutableArray<DependencyEdge> edges,
    ImmutableArray<string> unresolvedDeclarations)
{
    public string SourcePath { get; } = sourcePath;
    public string ProjectPath { get; } = projectPath;
    public string Target { get; } = target;
    public string Framework { get; } = framework;
    public string? RuntimeIdentifier { get; } = runtimeIdentifier;
    public string RootId { get; } = rootId;
    public ImmutableArray<DependencyNode> Nodes { get; } = nodes;
    public ImmutableArray<DependencyEdge> Edges { get; } = edges;
    public ImmutableArray<string> UnresolvedDeclarations { get; } = unresolvedDeclarations;
    public bool AnalyzerAssetsRecorded { get; init; }
}

[Fprog.FunctionalCore]
public sealed class DependencyTrace(string dependency, bool found, ImmutableArray<DependencyNode> path)
{
    public string Dependency { get; } = dependency;
    public bool Found { get; } = found;
    public ImmutableArray<DependencyNode> Path { get; } = path;
}

[Fprog.FunctionalCore]
public sealed class PolicyViolation(string pattern, DependencyNode dependency, ImmutableArray<DependencyNode> path)
{
    public string Pattern { get; } = pattern;
    public DependencyNode Dependency { get; } = dependency;
    public ImmutableArray<DependencyNode> Path { get; } = path;
}

[Fprog.FunctionalCore]
public sealed class PolicyReport(
    string sourcePath,
    string target,
    bool passed,
    ImmutableArray<PolicyViolation> violations,
    ImmutableArray<string> unresolvedDependencies)
{
    public string SourcePath { get; } = sourcePath;
    public string Target { get; } = target;
    public bool Passed { get; } = passed;
    public ImmutableArray<PolicyViolation> Violations { get; } = violations;
    public ImmutableArray<string> UnresolvedDependencies { get; } = unresolvedDependencies;
}

[Fprog.FunctionalCore]
public sealed class PublishAgeSetting(
    string source,
    string? sourceName,
    int minimumHours,
    ImmutableArray<string> exceptionPatterns,
    ImmutableArray<string> configFiles)
{
    public string Source { get; } = source;
    public string? SourceName { get; } = sourceName;
    public int MinimumHours { get; } = minimumHours;
    public ImmutableArray<string> ExceptionPatterns { get; } = exceptionPatterns;
    public ImmutableArray<string> ConfigFiles { get; } = configFiles;
}

[Fprog.FunctionalCore]
public sealed record PublishAgeCheck(string Result, string? Published, double? AgeHours, int MinimumHours, string? ExceptionPattern);

[Fprog.FunctionalCore]
public sealed record AssemblyIdentity(string Name, string Version, string? Culture, string? PublicKeyToken);

[Fprog.FunctionalCore]
public sealed record ApiParameter(string Name, string Type, string Passing, bool Optional, string? DefaultValue);

[Fprog.FunctionalCore]
public sealed class ApiGenericParameter(string name, ImmutableArray<string> constraints)
{
    public string Name { get; } = name;
    public ImmutableArray<string> Constraints { get; } = constraints;
}

[Fprog.FunctionalCore]
public sealed class ApiMember(
    string name,
    string kind,
    string accessibility,
    bool isStatic,
    string type,
    ImmutableArray<ApiParameter> parameters,
    ImmutableArray<ApiGenericParameter> genericParameters,
    ImmutableArray<string> accessors,
    string signature)
{
    public string Name { get; } = name;
    public string Kind { get; } = kind;
    public string Accessibility { get; } = accessibility;
    public bool IsStatic { get; } = isStatic;
    public string Type { get; } = type;
    public ImmutableArray<ApiParameter> Parameters { get; } = parameters;
    public ImmutableArray<ApiGenericParameter> GenericParameters { get; } = genericParameters;
    public ImmutableArray<string> Accessors { get; } = accessors;
    public string Signature { get; } = signature;
    public ApiParameter? Receiver { get; init; }
    public ImmutableArray<ApiGenericParameter>? ExtensionGenericParameters { get; init; }
    public bool? RequiresUnsafe { get; init; }
    public string? Experimental { get; init; }
    public string? Obsolete { get; init; }
    public bool? ObsoleteIsError { get; init; }
}

[Fprog.FunctionalCore]
public sealed class ApiType(
    string name,
    string kind,
    ImmutableArray<ApiGenericParameter> genericParameters,
    string? baseType,
    ImmutableArray<string> interfaces,
    ImmutableArray<ApiMember> members)
{
    public string Name { get; } = name;
    public string Kind { get; } = kind;
    public ImmutableArray<ApiGenericParameter> GenericParameters { get; } = genericParameters;
    public string? BaseType { get; } = baseType;
    public ImmutableArray<string> Interfaces { get; } = interfaces;
    public ImmutableArray<ApiMember> Members { get; } = members;
    public ImmutableArray<string> Modifiers { get; init; } = [];
    public ImmutableArray<string>? ClosedDerivedTypes { get; init; }
    public ImmutableArray<string>? UnionCases { get; init; }
    public string? Layout { get; init; }
    public ImmutableArray<string> Notes { get; init; } = [];
    public string? Experimental { get; init; }
    public string? Obsolete { get; init; }
    public bool? ObsoleteIsError { get; init; }
}

[Fprog.FunctionalCore]
public sealed class AssemblyReport(
    string sourcePath,
    AssemblyIdentity identity,
    string moduleVersionId,
    string? targetFramework,
    string? fileVersion,
    string? informationalVersion,
    bool isReferenceAssembly,
    ImmutableArray<AssemblyIdentity> references,
    ImmutableArray<ApiType> types)
{
    public string SourcePath { get; } = sourcePath;
    public AssemblyIdentity Identity { get; } = identity;
    public string ModuleVersionId { get; } = moduleVersionId;
    public string? TargetFramework { get; } = targetFramework;
    public string? FileVersion { get; } = fileVersion;
    public string? InformationalVersion { get; } = informationalVersion;
    public bool IsReferenceAssembly { get; } = isReferenceAssembly;
    public ImmutableArray<AssemblyIdentity> References { get; } = references;
    public ImmutableArray<ApiType> Types { get; } = types;
    public ImmutableArray<string> ForwardedTypes { get; init; } = [];
    public ImmutableSortedDictionary<string, string?> AssemblyMetadata { get; init; } =
        ImmutableSortedDictionary.Create<string, string?>(StringComparer.Ordinal);
    public ImmutableArray<string> DebugDirectoryKinds { get; init; } = [];
    public int? MemorySafetyRulesVersion { get; init; }
}

public sealed class InspectionException(
    string code,
    string message,
    string? input = null,
    IReadOnlyList<string>? candidates = null) : Exception(message)
{
    public string Code { get; } = code;
    public string? Input { get; } = input;
    public IReadOnlyList<string>? Candidates { get; } = candidates;
}
