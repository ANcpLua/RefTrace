using System.Collections.Immutable;
using Fprog;

namespace RefTrace.Core;

[Fprog.FunctionalCore]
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

[Fprog.FunctionalCore]
public sealed class TargetAssetsSnapshot(
    DependencyGraph graph,
    EquatableArray<string> packageFolders,
    ImmutableDictionary<string, PackageAssetInfo> packages)
{
    public DependencyGraph Graph { get; } = graph;
    public EquatableArray<string> PackageFolders { get; } = packageFolders;
    public ImmutableDictionary<string, PackageAssetInfo> Packages { get; } = packages;
}
