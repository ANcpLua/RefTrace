namespace RefTrace.Metadata;

public sealed record UnreachableMethod(
    string Assembly,
    string Type,
    string Method,
    string Signature,
    string Token,
    string Visibility)
{
    // From the portable PDB, when there is one.
    public SourceLocation? Location { get; init; }
}

public sealed record DiRegistration(
    string Caller,
    int IlOffset,
    string Lifetime,
    string ServiceType,
    string ImplementationType);

public sealed record CaptiveDependency(
    string SingletonService,
    string SingletonImplementation,
    string CapturedService,
    string CapturedLifetime,
    IReadOnlyList<string> Chain);

public sealed record DecoratorShape(
    string Assembly,
    string Type,
    string ServiceType,
    string Kind,
    string FieldName,
    IReadOnlyList<string> DelegatedMethods);

public sealed record GateCallSite(
    string Caller,
    string CallerToken,
    int IlOffset,
    string GateType,
    string GateMethod,
    string Key);

public sealed record ShapesReport(
    IReadOnlyList<string> SourcePaths,
    IReadOnlyList<string> Assemblies,
    int TypesScanned,
    int MethodBodiesScanned,
    bool Passed,
    IReadOnlyList<string> FailOnKinds,
    IReadOnlyList<UnreachableMethod> UnreachableMethods,
    IReadOnlyList<DiRegistration> DiRegistrations,
    IReadOnlyList<CaptiveDependency> CaptiveDependencies,
    IReadOnlyList<DependencyCycle> ConstructorCycles,
    IReadOnlyList<DecoratorShape> Decorators,
    IReadOnlyList<GateCallSite> Gates,
    IReadOnlyList<string> Limitations);
