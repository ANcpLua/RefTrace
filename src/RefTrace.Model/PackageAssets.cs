using System.Collections.Immutable;

namespace RefTrace.Core;

[Fprog.FunctionalCore]
public sealed class PackageAssetInfo(
    string id,
    string version,
    string? libraryPath,
    ImmutableArray<string> compileAssets,
    ImmutableArray<string> runtimeAssets,
    ImmutableArray<string> analyzerAssets,
    ImmutableArray<string> packageAnalyzerFiles,
    ImmutableArray<string> buildAssets,
    ImmutableArray<string> buildMultiTargetingAssets,
    ImmutableArray<string> runtimeTargetAssets,
    ImmutableArray<string> nativeAssets,
    ImmutableArray<string> contentFiles)
{
    public string Id { get; } = id;
    public string Version { get; } = version;
    public string? LibraryPath { get; } = libraryPath;
    public ImmutableArray<string> CompileAssets { get; } = compileAssets;
    public ImmutableArray<string> RuntimeAssets { get; } = runtimeAssets;
    public ImmutableArray<string> AnalyzerAssets { get; } = analyzerAssets;
    public ImmutableArray<string> PackageAnalyzerFiles { get; } = packageAnalyzerFiles;
    public ImmutableArray<string> BuildAssets { get; } = buildAssets;
    public ImmutableArray<string> BuildMultiTargetingAssets { get; } = buildMultiTargetingAssets;
    public ImmutableArray<string> RuntimeTargetAssets { get; } = runtimeTargetAssets;
    public ImmutableArray<string> NativeAssets { get; } = nativeAssets;
    public ImmutableArray<string> ContentFiles { get; } = contentFiles;
}

[Fprog.FunctionalCore]
public sealed class TargetAssetsSnapshot(
    DependencyGraph graph,
    ImmutableArray<string> packageFolders,
    ImmutableDictionary<string, PackageAssetInfo> packages)
{
    public DependencyGraph Graph { get; } = graph;
    public ImmutableArray<string> PackageFolders { get; } = packageFolders;
    public ImmutableDictionary<string, PackageAssetInfo> Packages { get; } = packages;
}
