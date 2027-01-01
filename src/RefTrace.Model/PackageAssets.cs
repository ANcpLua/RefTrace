using System.Collections.Immutable;
using Ward;

namespace RefTrace.Core;

[Ward.FunctionalCore]
public sealed record PackageAssetInfo(
    string Id,
    string Version,
    string? LibraryPath,
    EquatableArray<string> CompileAssets,
    EquatableArray<string> RuntimeAssets,
    EquatableArray<string> AnalyzerAssets,
    EquatableArray<string> PackageAnalyzerFiles,
    EquatableArray<string> BuildAssets,
    EquatableArray<string> BuildMultiTargetingAssets,
    EquatableArray<string> RuntimeTargetAssets,
    EquatableArray<string> NativeAssets,
    EquatableArray<string> ContentFiles);

[Ward.FunctionalCore]
public sealed class TargetAssetsSnapshot(
    DependencyGraph graph,
    EquatableArray<string> packageFolders,
    ImmutableDictionary<string, PackageAssetInfo> packages,
    ImmutableHashSet<string>? sameFrameworkPackageIds = null,
    ImmutableHashSet<string>? otherFrameworkPackageIds = null)
{
    public DependencyGraph Graph { get; } = graph;
    public EquatableArray<string> PackageFolders { get; } = packageFolders;
    public ImmutableDictionary<string, PackageAssetInfo> Packages { get; } = packages;
    public ImmutableHashSet<string> SameFrameworkPackageIds { get; } = sameFrameworkPackageIds ?? packages.Keys.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
    public ImmutableHashSet<string> OtherFrameworkPackageIds { get; } = otherFrameworkPackageIds ?? ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);
}
