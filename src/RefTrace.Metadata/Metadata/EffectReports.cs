namespace RefTrace.Metadata;

public sealed record SourceLocation(string File, int Line, int Column);

public sealed record DirectEffect(
    string Category,
    string Caller,
    string CallerToken,
    int IlOffset,
    string Instruction,
    string TargetAssembly,
    string TargetType,
    string TargetMember,
    string Reason)
{
    public SourceLocation? Location { get; init; }
}

public sealed record MethodEffectFinding(
    string Category,
    bool IsDirect,
    IReadOnlyList<string> WitnessPath,
    DirectEffect Evidence)
{
    // A step of the path is one of several methods the call can reach.
    public bool IsPossible { get; init; }
    // Where the path leaves the method itself.
    public SourceLocation? Location { get; init; }
}

public sealed record MethodEffectSummary(
    string Assembly,
    string Type,
    string Method,
    string Signature,
    string Token,
    bool PureInScannedAssemblies,
    IReadOnlyList<string> DirectCategories,
    IReadOnlyList<string> TransitiveCategories,
    IReadOnlyList<MethodEffectFinding> Findings);

public sealed record EffectViolation(
    string Category,
    string Assembly,
    string Type,
    string Method,
    string Signature,
    bool IsDirect,
    IReadOnlyList<string> WitnessPath,
    DirectEffect Evidence)
{
    public bool IsPossible { get; init; }
    public SourceLocation? Location { get; init; }
}

public sealed record AssemblyPurity(string Assembly, int Methods, int PureMethods)
{
    public double PureShare => Methods == 0 ? 0 : Math.Round((double)PureMethods / Methods, 4);
}

// Change is "added" for a method the old assembly does not have, "removed" for one the new one does not have, else "changed".
public sealed record MethodEffectChange(
    string Assembly,
    string Type,
    string Method,
    string Signature,
    string Change,
    IReadOnlyList<MethodEffectFinding> Gained,
    IReadOnlyList<MethodEffectFinding> Lost);

public sealed record EffectChanges(
    IReadOnlyList<string> SourcePaths,
    // Nothing to compare with: every method of these counts as added.
    IReadOnlyList<string> AssembliesWithoutOld,
    IReadOnlyList<MethodEffectChange> Methods);

public sealed record EffectsReport(
    IReadOnlyList<string> SourcePaths,
    IReadOnlyList<string> Assemblies,
    int MethodsScanned,
    int MethodBodiesScanned,
    string CatalogVersion,
    bool DirectOnly,
    bool Passed,
    IReadOnlyList<string> ForbiddenCategories,
    IReadOnlyList<MethodEffectSummary> Methods,
    IReadOnlyList<EffectViolation> Violations,
    IReadOnlyList<string> Limitations)
{
    public IReadOnlyList<AssemblyPurity> Purity { get; init; } = [];
    // Projects of the same build that the scanned ones reference and nobody named. A call into them has no known effect.
    public IReadOnlyList<string> NotRead { get; init; } = [];
    // Set by --since; Methods then holds the changed methods alone.
    public EffectChanges? Changes { get; init; }
    // Scanned assemblies carrying DebuggableAttribute with DisableOptimizations; used for CLI stderr notices.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> DebugAssemblies { get; init; } = [];
}

public sealed record EffectsQuery
{
    // Case-sensitive globs; none selects every method. A type matches when one of its globs does.
    public IReadOnlyList<string> Types { get; init; } = [];
    public string? Method { get; init; }
    public IReadOnlyList<string> Forbidden { get; init; } = [];
    // Forbids every category.
    public bool Pure { get; init; }
    public bool DirectOnly { get; init; }
    // Old builds to compare with: assemblies, or folders that hold them.
    public IReadOnlyList<string> Since { get; init; } = [];
}
