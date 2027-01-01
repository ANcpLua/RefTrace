using System.Collections.Immutable;
using NuGet.Frameworks;
using NuGet.ProjectModel;

namespace RefTrace.Core;

public static class AssetsInspector
{
    public static DependencyGraph Read(string path, string? target = null)
    {
        var fullPath = Path.GetFullPath(path);
        using var stream = File.OpenRead(fullPath);
        return Read(stream, fullPath, target);
    }

    public static DependencyGraph Read(Stream stream, string sourcePath, string? target = null)
        => ReadTargetAssets(stream, sourcePath, target).Graph;

    public static TargetAssetsSnapshot ReadTargetAssets(string path, string? target = null, string? runtimeIdentifier = null)
    {
        var fullPath = Path.GetFullPath(path);
        using var stream = File.OpenRead(fullPath);
        return ReadTargetAssets(stream, fullPath, target, runtimeIdentifier);
    }

    public static TargetAssetsSnapshot ReadTargetAssets(Stream stream, string sourcePath, string? target = null, string? runtimeIdentifier = null)
    {
        var file = ReadLockFile(stream, sourcePath);
        return ReadTarget(file, sourcePath, SelectTarget(file, sourcePath, target, runtimeIdentifier));
    }

    // One graph for each framework and runtime identifier of the project, or for those of the framework that is named.
    public static IReadOnlyList<DependencyGraph> ReadGraphs(string path, string? target)
    {
        var fullPath = Path.GetFullPath(path);
        using var stream = File.OpenRead(fullPath);
        var file = ReadLockFile(stream, fullPath);
        var named = string.IsNullOrWhiteSpace(target) ? null : SelectTarget(file, fullPath, target, null);
        return [.. file.Targets.Where(one => named is null || one == named || (string.IsNullOrEmpty(named.RuntimeIdentifier) && one.TargetFramework.Equals(named.TargetFramework)))
            .Select(one => ReadTarget(file, fullPath, one).Graph)];
    }

    private static LockFile ReadLockFile(Stream stream, string sourcePath)
    {
        var file = new LockFileFormat().Read(stream, sourcePath);
        if (file.Version is not (3 or 4) || file.Targets.Count == 0)
            throw new InspectionException("invalid-artifact", "Expected a restored project.assets.json in supported format 3 or 4 with at least one target.");
        if (file.LogMessages.Any(m => m.Level == NuGet.Common.LogLevel.Error))
            throw new InspectionException("restore-failed", "The assets file records a failed restore. Complete a successful restore before inspection.");
        return file;
    }

    private static TargetAssetsSnapshot ReadTarget(LockFile file, string sourcePath, LockFileTarget selected)
    {
        var framework = selected.TargetFramework.GetShortFolderName();
        var projectPath = file.PackageSpec?.RestoreMetadata?.ProjectPath
            ?? file.PackageSpec?.FilePath ?? sourcePath;
        const string rootId = "$project";
        var nodes = new List<DependencyNode>
        {
            new(rootId, "", "root", projectPath, [], [])
        };
        var edges = new List<DependencyEdge>();
        var unresolved = new List<string>();
        // Restore records analyzer assets only when the project sets RestoreEnableAnalyzerAssets.
        // Without it, an empty list would wrongly claim that a package has no analyzers.
        var analyzersRecorded = file.PackageSpec?.RestoreMetadata?.RestoreEnableAnalyzerAssets == true
            || selected.Libraries.Any(l => l.AnalyzerAssets.Count != 0);
        var libraries = new Dictionary<string, LockFileLibrary>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in file.Libraries)
        {
            if (string.IsNullOrWhiteSpace(entry.Name) || entry.Version is null)
                throw new InspectionException("invalid-artifact", "A library entry in project.assets.json has no valid name or version.", sourcePath);
            libraries.TryAdd(Key(entry.Name, entry.Version.ToNormalizedString()), entry);
        }
        var packageAssets = new Dictionary<string, PackageAssetInfo>(StringComparer.OrdinalIgnoreCase);
        var seenLibraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootId };
        var resolvedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootId };

        foreach (var library in selected.Libraries.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(library.Name) || library.Version is null)
                throw new InspectionException("invalid-artifact", $"A library in target '{selected.Name}' has no valid name or version.");
            if (!seenLibraries.Add(library.Name))
                throw new InspectionException("invalid-artifact", $"Target '{selected.Name}' records dependency '{library.Name}' more than once.", sourcePath);
            var version = library.Version.ToNormalizedString();
            libraries.TryGetValue(Key(library.Name, version), out var metadata);
            var kind = library.Type ?? metadata?.Type ?? "unknown";
            if (!string.Equals(kind, "unresolved", StringComparison.Ordinal))
                resolvedIds.Add(library.Name);
            var compile = library.CompileTimeAssemblies.Select(a => a.Path).Order(StringComparer.Ordinal).ToImmutableArray();
            var runtime = library.RuntimeAssemblies.Select(a => a.Path).Order(StringComparer.Ordinal).ToImmutableArray();
            ImmutableArray<string>? analyzers = analyzersRecorded ? library.AnalyzerAssets.Select(a => a.Path).Order(StringComparer.Ordinal).ToImmutableArray() : null;
            nodes.Add(new DependencyNode(
                library.Name, version, kind,
                // The restore writes it as seen from the project that references it.
                kind == "project" && (metadata?.MSBuildProject ?? metadata?.Path) is { } recorded ? Path.GetFullPath(recorded, Path.GetDirectoryName(Path.GetFullPath(projectPath))!) : null,
                compile, runtime, analyzers));
            if (string.Equals(kind, "package", StringComparison.OrdinalIgnoreCase))
            {
                var packageAnalyzers = (metadata?.Files ?? [])
                    .Where(path => path.StartsWith("analyzers/", StringComparison.OrdinalIgnoreCase)
                        && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                        && !IsPlaceholder(path))
                    .Order(StringComparer.Ordinal)
                    .ToImmutableArray();
                packageAssets[library.Name] = new(
                    library.Name,
                    version,
                    metadata?.Path,
                    NonPlaceholders(compile),
                    NonPlaceholders(runtime),
                    NonPlaceholders(analyzers ?? []),
                    packageAnalyzers,
                    NonPlaceholders(library.Build.Select(item => item.Path)),
                    NonPlaceholders(library.BuildMultiTargeting.Select(item => item.Path)),
                    NonPlaceholders(library.RuntimeTargets.Select(item => item.Path)),
                    NonPlaceholders(library.NativeLibraries.Select(item => item.Path)),
                    NonPlaceholders(library.ContentFiles.Select(item => item.Path)));
            }
            foreach (var dependency in library.Dependencies)
                edges.Add(new(library.Name, dependency.Id, dependency.VersionRange.ToNormalizedString()));
        }

        var nodeIds = new HashSet<string>(seenLibraries, StringComparer.OrdinalIgnoreCase);
        foreach (var edge in edges)
        {
            // NuGet can retain dependency constraints whose libraries were excluded
            // by project-reference asset filtering. Preserve them as unresolved evidence.
            if (nodeIds.Add(edge.To))
                nodes.Add(new(edge.To, "", "unresolved", null, [], []));
        }

        var groups = file.ProjectFileDependencyGroups.Where(g =>
            string.IsNullOrEmpty(g.FrameworkName)
            || string.Equals(g.FrameworkName, selected.TargetAlias, StringComparison.OrdinalIgnoreCase)
            || NuGetFramework.Parse(g.FrameworkName).Equals(selected.TargetFramework)).ToArray();
        if (groups.Length == 0)
            throw new InspectionException("invalid-artifact", $"No direct-dependency group was recorded for target '{selected.Name}'.");

        foreach (var declaration in groups.SelectMany(g => g.Dependencies).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var separator = declaration.IndexOf(' ');
            var id = separator < 0 ? declaration : declaration[..separator];
            if (resolvedIds.Contains(id))
                edges.Add(new(rootId, id, separator < 0 ? "" : declaration[(separator + 1)..]));
            else
                unresolved.Add(declaration);
        }

        var graph = new DependencyGraph(sourcePath, projectPath, selected.Name, framework,
            string.IsNullOrEmpty(selected.RuntimeIdentifier) ? null : selected.RuntimeIdentifier,
            rootId, [.. nodes], edges.OrderBy(e => e.From, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.To, StringComparer.OrdinalIgnoreCase).ToImmutableArray(),
            unresolved.Order(StringComparer.OrdinalIgnoreCase).ToImmutableArray()) { AnalyzerAssetsRecorded = analyzersRecorded };
        var folders = file.PackageFolders.Select(folder => folder.Path).Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.Ordinal).ToImmutableArray();
        var sameFrameworkPackageIds = file.Targets
            .Where(t => t.TargetFramework.Equals(selected.TargetFramework))
            .SelectMany(t => t.Libraries)
            .Where(l => string.Equals(l.Type, "package", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(l.Name))
            .Select(l => l.Name!)
            .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        var otherFrameworkPackageIds = file.Targets
            .Where(t => !t.TargetFramework.Equals(selected.TargetFramework))
            .SelectMany(t => t.Libraries)
            .Where(l => string.Equals(l.Type, "package", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(l.Name))
            .Select(l => l.Name!)
            .Where(name => !sameFrameworkPackageIds.Contains(name))
            .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        return new(graph, folders, packageAssets.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase), sameFrameworkPackageIds, otherFrameworkPackageIds);
    }

    private static LockFileTarget SelectTarget(LockFile file, string sourcePath, string? target, string? runtimeIdentifier)
    {
        LockFileTarget[] matches;
        if (string.IsNullOrWhiteSpace(target))
        {
            matches = Frameworks(file);
        }
        else
        {
            matches = !string.IsNullOrWhiteSpace(runtimeIdentifier)
                ? file.Targets.Where(t => MatchesTarget(t, $"{target}/{runtimeIdentifier}")).ToArray()
                : [];
            if (matches.Length != 1)
                matches = file.Targets.Where(t => MatchesTarget(t, target)).ToArray();
            if (matches.Length == 0 && string.IsNullOrWhiteSpace(runtimeIdentifier)
                && file.Targets.Count == 1 && MatchesFrameworkOnly(file.Targets[0], target))
                matches = [file.Targets[0]];
        }

        if (matches.Length == 1) return matches[0];

        var choices = file.Targets.Select(t => t.Name).Order(StringComparer.Ordinal).ToArray();
        throw new InspectionException(matches.Length == 0 ? "target-not-found" : "ambiguous-target",
            "Select exactly one recorded target with --framework.", sourcePath, choices);
    }

    // A restore for a runtime identifier records net11.0/osx-arm64 beside net11.0, which is no second framework.
    private static LockFileTarget[] Frameworks(LockFile file)
    {
        var frameworks = file.Targets.Where(t => string.IsNullOrEmpty(t.RuntimeIdentifier)).ToArray();
        return frameworks.Length != 0 ? frameworks : [.. file.Targets];
    }

    private static bool MatchesFrameworkOnly(LockFileTarget target, string selection)
        => string.Equals(target.TargetFramework.GetShortFolderName(), selection, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(target.TargetAlias)
                && string.Equals(target.TargetAlias, selection, StringComparison.OrdinalIgnoreCase));

    private static ImmutableArray<string> NonPlaceholders(IEnumerable<string> paths)
        => paths.Where(path => !string.IsNullOrWhiteSpace(path) && !IsPlaceholder(path))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

    private static bool IsPlaceholder(string path)
        => path.EndsWith("/_._", StringComparison.Ordinal) || path.EndsWith("\\_._", StringComparison.Ordinal)
            || string.Equals(path, "_._", StringComparison.Ordinal);

    private static bool MatchesTarget(LockFileTarget target, string selection)
    {
        var suffix = string.IsNullOrEmpty(target.RuntimeIdentifier) ? "" : "/" + target.RuntimeIdentifier;
        return string.Equals(target.Name, selection, StringComparison.OrdinalIgnoreCase)
            || string.Equals(target.TargetFramework.GetShortFolderName() + suffix, selection, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(target.TargetAlias)
                && string.Equals(target.TargetAlias + suffix, selection, StringComparison.OrdinalIgnoreCase));
    }

    private static string Key(string name, string version) => name + "/" + version;
}
