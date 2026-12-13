namespace RefTrace.Metadata;

public sealed record DirectEffect(
    string Category,
    string Caller,
    string CallerToken,
    int IlOffset,
    string Instruction,
    string TargetAssembly,
    string TargetType,
    string TargetMember,
    string Reason);

public sealed record MethodEffectFinding(
    string Category,
    bool IsDirect,
    IReadOnlyList<string> WitnessPath,
    DirectEffect Evidence);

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
    DirectEffect Evidence);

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
    IReadOnlyList<string> Limitations);
