using System.Collections.Immutable;
using Ward;

namespace RefTrace.Core;

// AnalyzerAssets is null when the restore did not record analyzer assets (NuGet 8.0, RestoreEnableAnalyzerAssets).
[Ward.FunctionalCore]
public sealed record DependencyNode(
    string Id, string Version, string Kind, string? ProjectPath,
    EquatableArray<string> CompileAssets, EquatableArray<string> RuntimeAssets,
    EquatableArray<string>? AnalyzerAssets = null);

[Ward.FunctionalCore]
public sealed record DependencyEdge(string From, string To, string RequestedVersion);

[Ward.FunctionalCore]
public sealed record DependencyGraph(
    string SourcePath, string ProjectPath, string Target, string Framework,
    string? RuntimeIdentifier, string RootId,
    EquatableArray<DependencyNode> Nodes, EquatableArray<DependencyEdge> Edges,
    EquatableArray<string> UnresolvedDeclarations)
{
    public bool AnalyzerAssetsRecorded { get; init; }
}

[Ward.FunctionalCore]
public sealed record DependencyTrace(string Dependency, bool Found, EquatableArray<DependencyNode> Path)
{
    // The direct dependencies that lead to it besides the one on Path.
    public EquatableArray<string> AlsoThrough { get; init; } = [];
}

[Ward.FunctionalCore]
public sealed record PolicyViolation(string Pattern, DependencyNode Dependency, EquatableArray<DependencyNode> Path)
{
    // The frameworks and runtime identifiers that have it, when more than one target was read.
    public string? Target { get; init; }
}

[Ward.FunctionalCore]
public sealed record PolicyReport(string SourcePath, string Target, bool Passed,
    EquatableArray<PolicyViolation> Violations, EquatableArray<string> UnresolvedDependencies)
{
    // What a passed check held its rules against. Without it, a check that saw nothing reads like any other pass.
    public string? Summary { get; init; }
}

[Ward.FunctionalCore]
public sealed record PublishAgeSetting(string Source, string? SourceName, int MinimumHours,
    EquatableArray<string> ExceptionPatterns, EquatableArray<string> ConfigFiles);

[Ward.FunctionalCore]
public sealed record PublishAgeCheck(string Result, string? Published, double? AgeHours, int MinimumHours, string? ExceptionPattern);

[Ward.FunctionalCore]
public sealed record AssemblyIdentity(string Name, string Version, string? Culture, string? PublicKeyToken);

[Ward.FunctionalCore]
public sealed record ApiParameter(string Name, string Type, string Passing, bool Optional, string? DefaultValue);

[Ward.FunctionalCore]
public sealed record ApiGenericParameter(string Name, EquatableArray<string> Constraints)
{
    // "in" or "out", for a type parameter of an interface or a delegate.
    public string? Variance { get; init; }
}

[Ward.FunctionalCore]
public sealed record ApiMember(string Name, string Kind, string Accessibility, bool IsStatic,
    string Type, EquatableArray<ApiParameter> Parameters, EquatableArray<ApiGenericParameter> GenericParameters,
    EquatableArray<string> Accessors, string Signature)
{
    public ApiParameter? Receiver { get; init; }
    public EquatableArray<ApiGenericParameter>? ExtensionGenericParameters { get; init; }
    public bool? RequiresUnsafe { get; init; }
    public string? Experimental { get; init; }
    public string? Obsolete { get; init; }
    public bool? ObsoleteIsError { get; init; }
}

[Ward.FunctionalCore]
public sealed record ApiType(string Name, string Kind, EquatableArray<ApiGenericParameter> GenericParameters,
    string? BaseType, EquatableArray<string> Interfaces, EquatableArray<ApiMember> Members)
{
    public EquatableArray<string> Modifiers { get; init; } = [];
    public EquatableArray<string>? ClosedDerivedTypes { get; init; }
    public EquatableArray<string>? UnionCases { get; init; }
    public string? Layout { get; init; }
    public EquatableArray<string> Notes { get; init; } = [];
    public string? Experimental { get; init; }
    public string? Obsolete { get; init; }
    public bool? ObsoleteIsError { get; init; }
}

// A type that moved to another assembly and that this one still answers for.
[Ward.FunctionalCore]
public sealed record ForwardedType(string Name, string Assembly);

[Ward.FunctionalCore]
public sealed class AssemblyReport(
    string sourcePath,
    AssemblyIdentity identity,
    string moduleVersionId,
    string? targetFramework,
    string? fileVersion,
    string? informationalVersion,
    bool isReferenceAssembly,
    EquatableArray<AssemblyIdentity> references,
    EquatableArray<ApiType> types)
{
    public string SourcePath { get; } = sourcePath;
    public AssemblyIdentity Identity { get; } = identity;
    public string ModuleVersionId { get; } = moduleVersionId;
    public string? TargetFramework { get; } = targetFramework;
    public string? FileVersion { get; } = fileVersion;
    public string? InformationalVersion { get; } = informationalVersion;
    public bool IsReferenceAssembly { get; } = isReferenceAssembly;
    public EquatableArray<AssemblyIdentity> References { get; } = references;
    public EquatableArray<ApiType> Types { get; } = types;
    public EquatableArray<string> ForwardedTypes { get; init; } = [];
    // Of those the ones that --type asks for, with the assembly they are in now.
    public EquatableArray<ForwardedType> Forwards { get; init; } = [];
    public ImmutableSortedDictionary<string, string?> AssemblyMetadata { get; init; } =
        ImmutableSortedDictionary.Create<string, string?>(StringComparer.Ordinal);
    public EquatableArray<string> DebugDirectoryKinds { get; init; } = [];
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

    // A name that matches nothing would read as a clean answer.
    public static InspectionException NoTypeMatches(string what, string pattern, params EquatableArray<ForwardedType> forwards)
        => new("invalid-argument", $"No {what} matches --type '{pattern}'. " + (forwards.FirstOrDefault() is { } forwarded
            ? $"{forwarded.Name} is in the assembly {forwarded.Assembly} now, and this one only forwards to it."
            : "Write the type's own name (Scaffold) or its full one (Ward.Cli.Scaffold, Outer+Inner), with '*' for the rest; case counts."));
}
