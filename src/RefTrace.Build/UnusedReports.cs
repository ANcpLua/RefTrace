namespace RefTrace.Build;

public sealed record UnusedOptions(
    string Target,
    bool Gate = false,
    string? Configuration = null,
    string? Framework = null,
    bool Build = false);

public sealed record UnusedCounts(
    int UnusedPackages,
    int UnusedCpmVersions,
    int OverScopedPackages,
    int FanOutBloat,
    int SdkProfileBloat,
    int TransitiveBloat,
    int AdvisoryBloat,
    int ClassifiedNonCode);

public sealed record UnusedFinding(
    string Category,
    string Severity,
    bool Fails,
    string Package,
    string Version,
    string Path,
    int Line,
    string Summary)
{
    public string? Project { get; init; }
    public string? Framework { get; init; }
    public string? Reason { get; init; }
    public string? BloatKind { get; init; }
    public string? AssetFramework { get; init; }
    public string? PrivateAssets { get; init; }
    public int? UsedCount { get; init; }
    public int? TotalCount { get; init; }
    public IReadOnlyList<string>? UsedBy { get; init; }
    public IReadOnlyList<string>? UnusedBy { get; init; }
    public IReadOnlyList<string>? LibraryTypes { get; init; }
    public IReadOnlyList<string>? LeakedPackages { get; init; }
    public IReadOnlyList<string>? WhyPath { get; init; }
    public IReadOnlyList<string>? Projects { get; init; }
    public IReadOnlyList<string>? InjectedPackages { get; init; }
    public string? Recommendation { get; init; }
    public string? DynamicLoadingNote { get; init; }
}

public sealed record ClassifiedPackage(
    string Project,
    string Framework,
    string Package,
    string Version,
    string Classification,
    string Evidence,
    string? Path = null,
    int Line = 0);

public sealed record SdkInjectedPackage(
    string Package,
    string Version,
    string SdkSource,
    string DefiningFile,
    IReadOnlyList<string> Projects);

public sealed record UnusedReport(
    string Solution,
    string Root,
    string Verdict,
    bool Gate,
    string? Configuration,
    string? Framework,
    int ProjectsInspected,
    UnusedCounts Counts,
    IReadOnlyList<UnusedFinding> Findings,
    IReadOnlyList<ClassifiedPackage> Classified,
    IReadOnlyList<SdkInjectedPackage> SdkInjected,
    IReadOnlyList<string> Notes);

// Internal C# 15 closed union modeling the resolved usage verdict of one direct PackageReference in one project TFM.
internal sealed record DirectAssemblyUsage(IReadOnlyList<string> Assemblies);
internal sealed record TransitiveAssemblyUsage(string ProviderPackage, IReadOnlyList<string> Assemblies);
internal sealed record ConditionalAttributeUsage(string File, int Line, string AttributeName, IReadOnlyList<string> Conditions);
internal sealed record NonCodePackageUsage(string Classification, string Evidence);
internal sealed record UnusedPackageUsage(string Reason, string? RedundantPinNote = null);

internal readonly union PackageUsageOutcome(
    DirectAssemblyUsage,
    TransitiveAssemblyUsage,
    ConditionalAttributeUsage,
    NonCodePackageUsage,
    UnusedPackageUsage)
{
    public bool CountsAsUsed => this switch
    {
        DirectAssemblyUsage => true,
        TransitiveAssemblyUsage => true,
        ConditionalAttributeUsage => true,
        NonCodePackageUsage => true,
        UnusedPackageUsage => false,
        null => throw new InvalidOperationException("Package usage outcome was not initialized.")
    };

    public bool IsCodeUsed => this switch
    {
        DirectAssemblyUsage => true,
        TransitiveAssemblyUsage => true,
        ConditionalAttributeUsage => true,
        NonCodePackageUsage => false,
        UnusedPackageUsage => false,
        null => throw new InvalidOperationException("Package usage outcome was not initialized.")
    };

    public string ShortEvidence => this switch
    {
        DirectAssemblyUsage direct => "assembly-ref: " + string.Join(", ", direct.Assemblies),
        TransitiveAssemblyUsage transitive => $"transitive-assembly-ref via {transitive.ProviderPackage}: {string.Join(", ", transitive.Assemblies)}",
        ConditionalAttributeUsage attr => attr.Conditions.Count > 0
            ? $"conditional-attribute: {attr.File}:{attr.Line} [{attr.AttributeName}] (Conditional: {string.Join(", ", attr.Conditions)})"
            : $"conditional-attribute: {attr.File}:{attr.Line} [{attr.AttributeName}]",
        NonCodePackageUsage nonCode => $"{nonCode.Classification}: {nonCode.Evidence}",
        UnusedPackageUsage unused => unused.Reason,
        null => throw new InvalidOperationException("Package usage outcome was not initialized.")
    };
}
