namespace RefTrace.Core;

// Detailed per-package asset metadata extracted from one target of project.assets.json.
// Placeholder entries (`_._`) are filtered out so empty NuGet sentinel files never mask unused packages.
public sealed record PackageAssetInfo(
    string Id,
    string Version,
    string? LibraryPath,
    IReadOnlyList<string> CompileAssets,
    IReadOnlyList<string> RuntimeAssets,
    IReadOnlyList<string> AnalyzerAssets,
    IReadOnlyList<string> PackageAnalyzerFiles,
    IReadOnlyList<string> BuildAssets,
    IReadOnlyList<string> BuildMultiTargetingAssets,
    IReadOnlyList<string> RuntimeTargetAssets,
    IReadOnlyList<string> NativeAssets,
    IReadOnlyList<string> ContentFiles);

// Full restore evidence for one target: the dependency graph plus NuGet package folders and non-placeholder asset lists.
public sealed record TargetAssetsSnapshot(
    DependencyGraph Graph,
    IReadOnlyList<string> PackageFolders,
    IReadOnlyDictionary<string, PackageAssetInfo> Packages);
