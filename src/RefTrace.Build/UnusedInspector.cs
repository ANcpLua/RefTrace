using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using RefTrace.Core;
using RefTrace.Metadata;

namespace RefTrace.Build;

// Solution-wide unused, over-scoped, helper fan-out, and SDK/transitive bloat inspector.
// Reads MSBuild evaluations, restored project.assets.json files, PE/IL metadata (via LayersInspector and
// AssemblyUsageInspector), and compiled C# source files (via CSharpText) without Roslyn or loading target DLLs.
public static partial class UnusedInspector
{
    public const string UnusedPackage = "unused-package";
    public const string UnusedCpmVersion = "unused-cpm-version";
    public const string OverScopedPackage = "over-scoped-package";
    public const string FanOutBloat = "fan-out-bloat";
    public const string SdkProfileBloat = "sdk-profile-bloat";
    public const string TransitiveBloat = "transitive-bloat";

    public static readonly IReadOnlyList<string> Categories =
    [
        UnusedPackage, UnusedCpmVersion, OverScopedPackage, FanOutBloat, SdkProfileBloat, TransitiveBloat
    ];

    private static readonly HashSet<string> OsSpecificPackageExact =
        [with(StringComparer.OrdinalIgnoreCase),
            "System.Security.Permissions",
            "Microsoft.Win32.SystemEvents",
            "System.Drawing.Common",
            "System.Speech",
            "System.Management",
            "System.ServiceProcess.ServiceController"];

    private static readonly HashSet<string> DefaultMsTestSdkExtensions =
        [with(StringComparer.OrdinalIgnoreCase),
            "MSTest.TestFramework",
            "MSTest.TestAdapter",
            "MSTest.Analyzers",
            "MSTest.SourceGeneration",
            "Microsoft.Testing.Platform",
            "Microsoft.Testing.Platform.MSBuild",
            "Microsoft.Testing.Extensions.CodeCoverage",
            "Microsoft.Testing.Extensions.TrxReport"];

    public static async Task<UnusedReport> RunAsync(UnusedOptions options, MachineHost host,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = WarningsInspector.ResolveTarget(options.Target, host.CurrentDirectory);
        var root = Path.GetDirectoryName(target)!;
        var isSolution = SolutionFolder.IsSolution(target);
        var repoRoot = SolutionFolder.FindRepositoryRoot(root) ?? root;
        var environment = SolutionFolder.Environment(root);
        var realPaths = new RealPathCache();

        Task<ProcessResult> Start(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
            => host.Run(new(executable, arguments, root, timeout, environment), cancellationToken);

        var projects = RuleInputs.Projects(target);
        if (projects.Count == 0)
            throw new InspectionException("project-not-found", "No .NET project was found to inspect.", target);

        var nonBuiltProjects = ReadNonBuiltSolutionProjects(target, realPaths);

        if (options.Build)
        {
            List<string> buildArgs = ["build", target, "-nologo", "-v:q", "-nr:false"];
            if (options.Configuration is not null) buildArgs.AddRange(["-c", options.Configuration]);
            var build = await Start("dotnet", buildArgs, TimeSpan.FromMinutes(30)).ConfigureAwait(false);
            if (build.ExitCode != 0)
                throw new InspectionException("build-failed",
                    $"dotnet build failed before inspecting unused dependencies:\n{SolutionFolder.LastLines(build.Output + "\n" + build.Error, 20)}", target);
        }

        var xmlCache = new XmlLocationCache();
        List<string> notes = [];
        var evaluations = await EvaluateAllProjectsAsync(projects, options.Configuration, options.Framework, repoRoot, xmlCache, Start, cancellationToken).ConfigureAwait(false);
        if (evaluations.Count == 0 && options.Framework is not null)
            throw new InspectionException("target-not-found", $"No project in '{SolutionFolder.Shown(target, root)}' targets '{options.Framework}'.", target);

        var packageMetaCache = new Dictionary<string, PackageAssemblyMetadata?>(SolutionFolder.PathComparer);
        var functionalBuildCache = new Dictionary<string, bool>(SolutionFolder.PathComparer);
        var sourceCache = new Dictionary<string, CompiledSources>(SolutionFolder.PathComparer);

        List<ProjectSnapshot> snapshots = [];
        foreach (var eval in evaluations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var shownProject = SolutionFolder.Shown(eval.ProjectPath, root);
            var realProjectPath = realPaths.Get(eval.ProjectPath);
            var isNonBuilt = nonBuiltProjects.Contains(realProjectPath);

            if (!File.Exists(eval.AssetsPath))
            {
                if (isNonBuilt)
                {
                    notes.Add($"skipped {shownProject} ({eval.Framework}): not built by the solution and not restored");
                    continue;
                }
                throw new InspectionException("restore-required",
                    $"Project '{shownProject}' has no restored assets file. Run `dotnet restore` (or pass --build) before `ref unused`.",
                    eval.AssetsPath);
            }

            var assets = AssetsInspector.ReadTargetAssets(eval.AssetsPath, NonEmpty(eval.Framework), NonEmpty(eval.RuntimeIdentifier));
            if (!realPaths.Same(assets.Graph.ProjectPath, eval.ProjectPath))
                throw new InspectionException("mismatched-assets",
                    $"The assets file for '{shownProject}' belongs to '{assets.Graph.ProjectPath}'. Restore the project again.",
                    eval.AssetsPath);

            AssemblyUsageInfo? assemblyUsage = null;
            LayersReport? layers = null;
            var hasTargetAssembly = !string.IsNullOrWhiteSpace(eval.TargetPath) && File.Exists(eval.TargetPath);
            // Note: <PackAsTool>true</PackAsTool> sets IncludeBuildOutput=false for NuGet lib/ packing while still compiling TargetPath.
            var expectsAssembly = !string.Equals(eval.OutputType, "None", StringComparison.OrdinalIgnoreCase)
                && (hasTargetAssembly
                    || eval.PackAsTool
                    || !string.Equals(eval.IncludeBuildOutput, "false", StringComparison.OrdinalIgnoreCase)
                    || eval.CompileFiles.Count > 0);

            if (expectsAssembly)
            {
                if (!hasTargetAssembly)
                {
                    if (isNonBuilt)
                    {
                        notes.Add($"skipped {shownProject} ({eval.Framework}): not built by the solution");
                        continue;
                    }
                    var hint = BuildRequiredHint(eval.TargetPath, options.Configuration);
                    throw new InspectionException("build-required",
                        $"Compiled assembly for '{shownProject}' ({eval.Framework}) was not found at '{eval.TargetPath}'. Build the solution first{hint} or pass --build.",
                        eval.TargetPath);
                }
                assemblyUsage = AssemblyUsageInspector.ReadAssembly(eval.TargetPath);
                layers = LayersInspector.Read([eval.TargetPath]);
            }
            else
            {
                notes.Add($"{shownProject} ({eval.Framework}): produces no managed output assembly; code-usage checks are skipped");
            }

            snapshots.Add(new(eval, realProjectPath, shownProject, assets, GraphIndex.Build(assets.Graph), assemblyUsage, layers));
        }

        if (snapshots.Count == 0)
            throw new InspectionException("project-not-found", "No built .NET project was available to inspect.", target);

        // Step 1: Classify every direct PackageReference across all evaluated project TFMs.
        List<EvaluatedPackageRef> allEvaluatedRefs = [];
        List<ClassifiedPackage> classified = [];
        Dictionary<(string Package, string Version, string SdkSource, string DefiningFile), SortedSet<string>> sdkInjectedMap = [];

        foreach (var snapshot in snapshots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var globalById = snapshot.Eval.GlobalPackageReferences
                .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

            // Deduplicate PackageReference items per project TFM by package ID (keep first repo-owned if duplicated).
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pkgRef in snapshot.Eval.PackageReferences)
            {
                if (!seenIds.Add(pkgRef.Id)) continue;
                var effectiveDefining = ResolveEffectiveDefiningFile(pkgRef, globalById, out var isGlobalRef);
                var origin = ClassifyOrigin(pkgRef, effectiveDefining, snapshot.RealProjectPath, repoRoot, realPaths);

                if (!snapshot.Assets.Packages.TryGetValue(pkgRef.Id, out var pkgAssets))
                {
                    // Pruned or condition-excluded at restore time; not present in this target's resolved packages.
                    continue;
                }

                if (origin == RefOrigin.Sdk)
                {
                    var sdkSource = DescribeSdkSource(pkgRef, effectiveDefining, snapshot.Eval);
                    var key = (pkgAssets.Id, pkgAssets.Version, sdkSource, Path.GetFileName(effectiveDefining));
                    if (!sdkInjectedMap.TryGetValue(key, out var list))
                    {
                        list = new(StringComparer.Ordinal);
                        sdkInjectedMap[key] = list;
                    }
                    list.Add(snapshot.ShownProject);
                    continue;
                }

                var definingLine = xmlCache.FindPackageReferenceLine(effectiveDefining, pkgRef.Id, isGlobalRef);
                var realDefining = string.IsNullOrWhiteSpace(effectiveDefining) ? snapshot.RealProjectPath : realPaths.Get(effectiveDefining);
                var shownDefining = SolutionFolder.Shown(realDefining, root);

                PackageUsageOutcome outcome;
                if (snapshot.AssemblyUsage is null)
                {
                    outcome = new NonCodePackageUsage("no-build-output", "project produces no managed assembly");
                }
                else
                {
                    outcome = EvaluatePackageUsage(
                        snapshot, pkgRef, pkgAssets, isGlobalRef, root,
                        packageMetaCache, functionalBuildCache, sourceCache);
                }

                allEvaluatedRefs.Add(new(snapshot, pkgRef, pkgAssets, origin, realDefining, shownDefining, definingLine, isGlobalRef, outcome));

                // Record non-IL / conditional-attribute classifications transparently in the report.
                switch (outcome)
                {
                    case NonCodePackageUsage nonCode:
                        classified.Add(new(snapshot.ShownProject, snapshot.Eval.Framework, pkgAssets.Id, pkgAssets.Version,
                            nonCode.Classification, nonCode.Evidence, shownDefining, definingLine));
                        break;
                    case ConditionalAttributeUsage attr:
                        var condSuffix = attr.Conditions.Count > 0 ? $" (Conditional: {string.Join(", ", attr.Conditions)})" : "";
                        classified.Add(new(snapshot.ShownProject, snapshot.Eval.Framework, pkgAssets.Id, pkgAssets.Version,
                            "conditional-attribute", $"{attr.File}:{attr.Line} [{attr.AttributeName}]{condSuffix}", shownDefining, definingLine));
                        break;
                    case DirectAssemblyUsage:
                    case TransitiveAssemblyUsage:
                    case UnusedPackageUsage:
                        break;
                    case null:
                        throw new InvalidOperationException("Package usage outcome was not initialized.");
                }
            }
        }

        List<UnusedFinding> findings = [];

        // Step 2: Category 1a — direct dead <PackageReference> declared in a project's own file.
        foreach (var group in allEvaluatedRefs
            .Where(item => item.Origin == RefOrigin.Project)
            .GroupBy(item => (item.Snapshot.RealProjectPath, item.PackageAssets.Id), PathAndPackageComparer.Instance))
        {
            var entries = group.ToArray();
            if (entries.Any(entry => entry.Outcome.CountsAsUsed)) continue;

            var first = entries[0];
            var unused = first.Outcome switch
            {
                UnusedPackageUsage u => u,
                DirectAssemblyUsage or TransitiveAssemblyUsage or ConditionalAttributeUsage or NonCodePackageUsage =>
                    throw new InvalidOperationException("Expected unused package outcome."),
                null => throw new InvalidOperationException("Package usage outcome was not initialized.")
            };
            var frameworks = entries.Select(entry => entry.Snapshot.Eval.Framework).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var dynamicNote = DynamicLoadingSummary(entries.Select(entry => entry.Snapshot.AssemblyUsage));
            var summary = unused.RedundantPinNote is not null
                ? $"{first.PackageAssets.Id}/{first.PackageAssets.Version} has no code usage in {first.Snapshot.ShownProject} ({unused.RedundantPinNote})"
                : $"{first.PackageAssets.Id}/{first.PackageAssets.Version} has no code, attribute, analyzer, build, or native asset usage in {first.Snapshot.ShownProject}";

            findings.Add(new(UnusedPackage, "fail", true, first.PackageAssets.Id, first.PackageAssets.Version,
                first.ShownDefiningFile, first.DefiningLine, summary)
            {
                Project = first.Snapshot.ShownProject,
                Framework = string.Join(", ", frameworks),
                Reason = unused.RedundantPinNote ?? unused.Reason,
                PrivateAssets = NonEmpty(first.PackageRef.PrivateAssets),
                Recommendation = $"Remove <PackageReference Include=\"{first.PackageAssets.Id}\" /> from {first.ShownDefiningFile}.",
                DynamicLoadingNote = dynamicNote
            });
        }

        // Step 3: Category 2 — over-scoped (or completely dead) shared Directory.Build.props / .props <PackageReference>.
        // <GlobalPackageReference> items (such as repo-wide analyzers in Directory.Packages.props) are intentionally
        // repo-wide when active, and reported with <GlobalPackageReference> only if completely dead (0/N projects).
        foreach (var group in allEvaluatedRefs
            .Where(item => item.Origin == RefOrigin.SharedProps)
            .GroupBy(item => (item.RealDefiningFile, item.PackageAssets.Id), PathAndPackageComparer.Instance))
        {
            var byProject = group
                .GroupBy(item => item.Snapshot.RealProjectPath, SolutionFolder.PathComparer)
                .Select(projectGroup =>
                {
                    var items = projectGroup.ToArray();
                    var used = items.Any(item => item.Outcome.CountsAsUsed);
                    var evidence = items.FirstOrDefault(item => item.Outcome.CountsAsUsed)?.Outcome.ShortEvidence;
                    return (items[0].Snapshot.ShownProject, Used: used, Evidence: evidence, Sample: items[0]);
                })
                .OrderBy(entry => entry.ShownProject, StringComparer.Ordinal)
                .ToArray();

            var usedProjects = byProject.Where(entry => entry.Used).ToArray();
            var unusedProjects = byProject.Where(entry => !entry.Used).ToArray();
            if (unusedProjects.Length == 0) continue;

            var first = byProject[0].Sample;
            if (usedProjects.Length == 0)
            {
                var elementName = first.IsGlobalRef ? "GlobalPackageReference" : "PackageReference";
                var summary = $"{first.PackageAssets.Id}/{first.PackageAssets.Version} injected by {first.ShownDefiningFile} is unused in all {byProject.Length} projects";
                findings.Add(new(UnusedPackage, "fail", true, first.PackageAssets.Id, first.PackageAssets.Version,
                    first.ShownDefiningFile, first.DefiningLine, summary)
                {
                    Reason = "no code, attribute, analyzer, build, or native asset usage in any receiving project",
                    PrivateAssets = NonEmpty(first.PackageRef.PrivateAssets),
                    UsedCount = 0,
                    TotalCount = byProject.Length,
                    UnusedBy = unusedProjects.Select(entry => entry.ShownProject).ToArray(),
                    Recommendation = $"Remove <{elementName} Include=\"{first.PackageAssets.Id}\" /> from {first.ShownDefiningFile}."
                });
            }
            else if (!first.IsGlobalRef)
            {
                var usedList = usedProjects.Select(entry => entry.ShownProject).ToArray();
                var unusedList = unusedProjects.Select(entry => entry.ShownProject).ToArray();
                var evidenceSummary = string.Join("; ", usedProjects.Where(entry => entry.Evidence is not null)
                    .Select(entry => $"{Path.GetFileNameWithoutExtension(entry.ShownProject)} ({entry.Evidence})"));
                var summary = $"{first.PackageAssets.Id}/{first.PackageAssets.Version} in {first.ShownDefiningFile} is used by {usedProjects.Length} of {byProject.Length} projects";
                findings.Add(new(OverScopedPackage, "fail", true, first.PackageAssets.Id, first.PackageAssets.Version,
                    first.ShownDefiningFile, first.DefiningLine, summary)
                {
                    Reason = evidenceSummary.Length == 0 ? null : evidenceSummary,
                    PrivateAssets = NonEmpty(first.PackageRef.PrivateAssets),
                    UsedCount = usedProjects.Length,
                    TotalCount = byProject.Length,
                    UsedBy = usedList,
                    UnusedBy = unusedList,
                    Recommendation = $"Move <PackageReference Include=\"{first.PackageAssets.Id}\" /> from {first.ShownDefiningFile} to {string.Join(", ", usedList)}."
                });
            }
        }

        // Step 4: Category 1b — dead CPM <PackageVersion> entries in Directory.Packages.props.
        CheckUnusedCpmVersions(snapshots, isSolution, root, repoRoot, realPaths, xmlCache, findings, notes);

        // Step 5: Category 3 — helper-library fan-out bloat (reusing LayersInspector + AssetsInspector).
        CheckFanOutBloat(snapshots, allEvaluatedRefs, root, realPaths, packageMetaCache, findings);

        // Step 6: Category 4 — SDK-injected profile bloat & transitive bloat with `ref why` paths.
        CheckSdkAndTransitiveBloat(snapshots, root, repoRoot, realPaths, xmlCache, findings);

        var sortedFindings = findings
            .OrderBy(finding => finding.Fails ? 0 : 1)
            .ThenBy(finding => CategoryOrder(finding.Category))
            .ThenBy(finding => finding.Path, StringComparer.Ordinal)
            .ThenBy(finding => finding.Line)
            .ThenBy(finding => finding.Package, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var sortedClassified = classified
            .Distinct()
            .OrderBy(item => item.Project, StringComparer.Ordinal)
            .ThenBy(item => item.Package, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var sdkInjected = sdkInjectedMap
            .Select(pair => new SdkInjectedPackage(pair.Key.Package, pair.Key.Version, pair.Key.SdkSource, pair.Key.DefiningFile, pair.Value.ToArray()))
            .OrderBy(item => item.SdkSource, StringComparer.Ordinal)
            .ThenBy(item => item.Package, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var counts = new UnusedCounts(
            sortedFindings.Count(finding => finding.Category == UnusedPackage),
            sortedFindings.Count(finding => finding.Category == UnusedCpmVersion),
            sortedFindings.Count(finding => finding.Category == OverScopedPackage),
            sortedFindings.Count(finding => finding.Category == FanOutBloat),
            sortedFindings.Count(finding => finding.Category == SdkProfileBloat),
            sortedFindings.Count(finding => finding.Category == TransitiveBloat && finding.Fails),
            sortedFindings.Count(finding => finding.Category == TransitiveBloat && !finding.Fails),
            sortedClassified.Length);

        var verdict = sortedFindings.Any(finding => finding.Fails) ? "fail" : "pass";
        var projectsInspected = snapshots.Select(snapshot => snapshot.Eval.ProjectPath).Distinct(SolutionFolder.PathComparer).Count();

        return new(
            target,
            root,
            verdict,
            options.Gate,
            options.Configuration,
            options.Framework,
            projectsInspected,
            counts,
            sortedFindings,
            sortedClassified,
            sdkInjected,
            notes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    private static PackageUsageOutcome EvaluatePackageUsage(
        ProjectSnapshot snapshot,
        EvaluatedPackageReference pkgRef,
        PackageAssetInfo pkgAssets,
        bool isGlobalRef,
        string root,
        Dictionary<string, PackageAssemblyMetadata?> packageMetaCache,
        Dictionary<string, bool> functionalBuildCache,
        Dictionary<string, CompiledSources> sourceCache)
    {
        var asmUsage = snapshot.AssemblyUsage!;
        var graph = snapshot.Assets.Graph;

        // 1. Direct assembly reference (AssemblyRef / assembly-level CustomAttribute / TypeForwardedTo).
        var ownAssemblies = PackageAssemblyNames(pkgAssets, snapshot.Assets.PackageFolders, packageMetaCache);
        var directMatches = ownAssemblies.Where(asmUsage.ReferencedAssemblies.Contains).Order(StringComparer.Ordinal).ToArray();
        if (directMatches.Length > 0)
            return new DirectAssemblyUsage(directMatches);

        // 2. Transitive package closure (sole provider, same-family companion, or metapackage).
        var transitivePackages = ReachablePackagesFrom(snapshot.GraphIndex, pkgAssets.Id);
        var reachableWithoutPkg = ReachableWithoutDirectEdge(snapshot.GraphIndex, pkgAssets.Id);
        var isMetapackage = pkgAssets.CompileAssets.IsEmpty && pkgAssets.RuntimeAssets.IsEmpty;

        foreach (var transitiveId in transitivePackages)
        {
            if (!snapshot.Assets.Packages.TryGetValue(transitiveId, out var transAssets)) continue;
            var transAssemblies = PackageAssemblyNames(transAssets, snapshot.Assets.PackageFolders, packageMetaCache);
            var matched = transAssemblies.Where(asmUsage.ReferencedAssemblies.Contains).Order(StringComparer.Ordinal).ToArray();
            if (matched.Length == 0) continue;

            var isSoleProvider = !reachableWithoutPkg.Contains(transitiveId);
            var isSameFamily = IsSamePackageFamily(pkgAssets.Id, transitiveId);
            var isMetapackageConsumer = isMetapackage && !IsSharedBclPackage(transitiveId);
            if (isSoleProvider || isSameFamily || isMetapackageConsumer)
                return new TransitiveAssemblyUsage(transitiveId, matched);
        }

        // 3. Compile-time-stripped [Conditional] attribute packages (e.g. JetBrains.Annotations).
        var conditionalAttrs = CollectConditionalAttributes(pkgAssets, transitivePackages, reachableWithoutPkg, snapshot.Assets, packageMetaCache);
        IReadOnlyList<UnreadSource> unread = [];
        if (conditionalAttrs.Count > 0)
        {
            var sources = LoadCompiledSources(snapshot.Eval, root, sourceCache);
            if (ConditionalAttributeScanner.FindFirstMatch(sources.Files, snapshot.Eval.GlobalUsings, snapshot.Eval.GlobalUsingAliases, conditionalAttrs) is { } match)
                return new ConditionalAttributeUsage(match.File, match.Line, match.AttributeName, match.Conditions);
            unread = sources.Unread;
        }

        // 4. Honest non-code asset checks (analyzers, functional build/buildTransitive targets, contentFiles, native/runtime-only).
        var excluded = ParseAssetTokens(pkgRef.ExcludeAssets);
        var included = ParseAssetTokens(pkgRef.IncludeAssets);

        // 4a. Active Roslyn analyzers / source generators.
        if (!ExcludesAsset(excluded, included, "analyzers"))
        {
            if (FindActiveAnalyzerAsset(pkgAssets, transitivePackages, reachableWithoutPkg, snapshot.Assets) is { } analyzerAsset)
                return new NonCodePackageUsage("analyzer", analyzerAsset);
        }

        // 4b. Functional MSBuild props / targets / tasks (ignoring _._ placeholders and NETStandardCompatError-only targets).
        var includeBuild = !ExcludesAsset(excluded, included, "build");
        var includeBuildTransitive = !ExcludesAsset(excluded, included, "buildTransitive");
        if (includeBuild || includeBuildTransitive)
        {
            if (FindFunctionalBuildAsset(pkgAssets, transitivePackages, reachableWithoutPkg, snapshot.Assets, functionalBuildCache, includeBuild, includeBuildTransitive) is { } buildAsset)
                return new NonCodePackageUsage("build-assets", buildAsset);
        }

        // 4c. GeneratePathProperty="true" explicitly exposes $(Pkg<Id>) to MSBuild.
        if (string.Equals(pkgRef.GeneratePathProperty, "true", StringComparison.OrdinalIgnoreCase))
            return new NonCodePackageUsage("build-assets", $"GeneratePathProperty=true (Pkg{pkgAssets.Id.Replace('.', '_')})");

        // 4d. ContentFiles (source-only packages or bundled content).
        if (!ExcludesAsset(excluded, included, "contentFiles") && !pkgAssets.ContentFiles.IsEmpty)
            return new NonCodePackageUsage("content-files", pkgAssets.ContentFiles.AsSpan()[0]);

        // 4e. Native / runtime-only packages (e.g. DuckDB.NET.Bindings.Full native libraries, or compile-less runtime providers).
        if (FindNativeRuntimeAsset(pkgAssets, transitivePackages, reachableWithoutPkg, snapshot.Assets) is { } nativeAsset)
            return new NonCodePackageUsage("runtime-only", nativeAsset);

        if (!isGlobalRef
            && ((pkgAssets.CompileAssets.IsEmpty && (!pkgAssets.RuntimeAssets.IsEmpty || !pkgAssets.RuntimeTargetAssets.IsEmpty))
                || ExcludesAsset(excluded, included, "compile")))
        {
            var sample = pkgAssets.RuntimeAssets.FirstOrDefault() ?? pkgAssets.RuntimeTargetAssets.FirstOrDefault() ?? "runtime-only assets";
            return new NonCodePackageUsage("runtime-only", sample);
        }

        // 4f. Explicit transitive version pin (keeps a transitive dependency raised when CPM transitive pinning isn't already doing it).
        var transitiveParents = graph.Edges
            .Where(edge => edge.From != graph.RootId
                && string.Equals(edge.To, pkgAssets.Id, StringComparison.OrdinalIgnoreCase)
                && reachableWithoutPkg.Contains(edge.From))
            .OrderBy(edge => edge.From, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (transitiveParents.Length > 0)
        {
            var sampleParent = transitiveParents[0];
            snapshot.GraphIndex.NodesById.TryGetValue(sampleParent.From, out var parentNode);
            var parentLabel = parentNode is null || string.IsNullOrEmpty(parentNode.Version) ? sampleParent.From : $"{parentNode.Id}/{parentNode.Version}";
            var maxRequested = transitiveParents
                .Select(edge => ReleaseCatalog.RangeMinimum(edge.RequestedVersion))
                .OfType<string>()
                .OrderByDescending(ver => ver, Comparer<string>.Create(ReleaseCatalog.Compare))
                .FirstOrDefault();

            var raisesVersion = maxRequested is not null && ReleaseCatalog.Compare(pkgAssets.Version, maxRequested) > 0;
            if (raisesVersion)
            {
                var pinnedByCpmTransitive = snapshot.Eval.CentralPackageTransitivePinningEnabled
                    && string.IsNullOrWhiteSpace(pkgRef.VersionOverride)
                    && snapshot.Eval.PackageVersions.Any(pv => string.Equals(pv.Id, pkgAssets.Id, StringComparison.OrdinalIgnoreCase));
                if (!pinnedByCpmTransitive)
                {
                    return new NonCodePackageUsage("transitive-pin",
                        $"pins transitive dependency of {parentLabel} ({sampleParent.RequestedVersion}) to {pkgAssets.Version}");
                }
                var cpmShown = snapshot.Eval.DirectoryPackagesPropsPath is { Length: > 0 } cpm
                    ? SolutionFolder.Shown(cpm, root) : "Directory.Packages.props";
                return Unused($"transitive dependency of {parentLabel} ({sampleParent.RequestedVersion}) is already pinned to {pkgAssets.Version} by CentralPackageTransitivePinningEnabled in {cpmShown}");
            }

            return Unused($"already supplied transitively by {parentLabel} ({sampleParent.RequestedVersion})");
        }

        // 4g. Non-private dependency of an explicitly packable NuGet library (may intentionally flow to external package consumers).
        // Checking ExplicitlyPackable avoids Microsoft.NET.Sdk's default IsPackable=true hiding dead deps in normal libraries.
        if (snapshot.Eval.ExplicitlyPackable && !IsPrivateAll(pkgRef.PrivateAssets) && !isGlobalRef)
            return new NonCodePackageUsage("packable-dependency", "IsPackable=true with non-PrivateAssets=all; may export to NuGet consumers");

        return Unused();

        // The attributes looked for in step 3 leave no trace in the assembly: a source file that was not read can hold the only use.
        UnusedPackageUsage Unused(string? redundantPinNote = null) => unread.Count == 0
            ? new("no code, attribute, analyzer, build, or native asset usage", redundantPinNote)
            : throw new InspectionException("unreadable-source",
                $"Cannot tell whether '{snapshot.ShownProject}' ({snapshot.Eval.Framework}) uses {pkgAssets.Id}: only its source shows the package's attributes, "
                + $"and {unread.Count} of its source files could not be read, first {unread[0].File}: {unread[0].Reason}", unread[0].Path);
    }

    private static void CheckUnusedCpmVersions(
        IReadOnlyList<ProjectSnapshot> snapshots,
        bool isSolution,
        string root,
        string repoRoot,
        RealPathCache realPaths,
        XmlLocationCache xmlCache,
        List<UnusedFinding> findings,
        List<string> notes)
    {
        // Collect all repo-owned <PackageVersion> declarations grouped by defining file.
        Dictionary<string, Dictionary<string, (string Version, List<ProjectSnapshot> Projects)>> cpmFiles = new(SolutionFolder.PathComparer);

        foreach (var snapshot in snapshots)
        {
            if (!snapshot.Eval.ManagePackageVersionsCentrally) continue;
            foreach (var pv in snapshot.Eval.PackageVersions)
            {
                if (string.IsNullOrWhiteSpace(pv.DefiningFile)) continue;
                var realFile = realPaths.Get(pv.DefiningFile);
                if (!SolutionFolder.IsWithin(realFile, repoRoot)) continue;

                // When inspecting a single project, only judge a CPM file located inside that project's own directory.
                if (!isSolution && !SolutionFolder.IsWithin(realFile, Path.GetDirectoryName(snapshot.RealProjectPath)!))
                {
                    notes.Add($"CPM dead-version check skipped for shared {SolutionFolder.Shown(realFile, root)} when inspecting a single project; pass the solution to check it");
                    continue;
                }

                if (!cpmFiles.TryGetValue(realFile, out var entries))
                {
                    entries = new(StringComparer.OrdinalIgnoreCase);
                    cpmFiles[realFile] = entries;
                }
                if (!entries.TryGetValue(pv.Id, out var existing))
                    entries[pv.Id] = (pv.Version, [snapshot]);
                else
                    existing.Projects.Add(snapshot);
            }
        }

        if (cpmFiles.Count == 0) return;

        // Direct references across all evaluated projects.
        var evaluatedProjectPaths = snapshots.Select(s => s.RealProjectPath).ToHashSet(SolutionFolder.PathComparer);
        HashSet<string> allDirectRefs = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var snapshot in snapshots)
        {
            foreach (var pr in snapshot.Eval.PackageReferences) allDirectRefs.Add(pr.Id);
            foreach (var gpr in snapshot.Eval.GlobalPackageReferences) allDirectRefs.Add(gpr.Id);
        }

        var repoScanCache = new Dictionary<string, (Dictionary<string, List<string>> Unlisted, Dictionary<string, List<string>> EvaluatedOrProps)>(SolutionFolder.PathComparer);
        foreach (var (cpmFile, entries) in cpmFiles.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var cpmDir = Path.GetDirectoryName(cpmFile)!;
            if (!repoScanCache.TryGetValue(cpmDir, out var scanned))
            {
                scanned = ScanRepoXmlPackageRefs(cpmDir, evaluatedProjectPaths, realPaths);
                repoScanCache[cpmDir] = scanned;
            }
            var (unlistedRefs, conditionalRefs) = scanned;
            var shownCpm = SolutionFolder.Shown(cpmFile, root);

            foreach (var (pkgId, (version, consumers)) in entries.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (allDirectRefs.Contains(pkgId)) continue;
                if (unlistedRefs.TryGetValue(pkgId, out var unlistedProjects))
                {
                    notes.Add($"{shownCpm}: PackageVersion {pkgId}/{version} is referenced outside the solution by {string.Join(", ", unlistedProjects.Select(p => SolutionFolder.Shown(p, root)))}");
                    continue;
                }
                if (conditionalRefs.TryGetValue(pkgId, out var conditionalFiles))
                {
                    notes.Add($"{shownCpm}: PackageVersion {pkgId}/{version} is referenced conditionally in {string.Join(", ", conditionalFiles.Select(p => SolutionFolder.Shown(p, root)))} (inactive in this evaluation)");
                    continue;
                }

                // Active transitive pin when CentralPackageTransitivePinningEnabled=true on any consumer resolving this package.
                var pinnedTransitively = consumers.Any(snapshot =>
                    snapshot.Eval.CentralPackageTransitivePinningEnabled
                    && snapshot.Assets.Packages.ContainsKey(pkgId));
                if (pinnedTransitively) continue;

                var transitiveWithoutPinning = consumers
                    .Where(snapshot => snapshot.Assets.Packages.ContainsKey(pkgId))
                    .Select(snapshot => snapshot.ShownProject)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToArray();

                var line = xmlCache.FindPackageVersionLine(cpmFile, pkgId);
                // Guard against synthetic <PackageVersion> items emitted by SDK targets (e.g. MSTest.Sdk) that are not written in the repo's CPM XML.
                if (line <= 0) continue;
                var summary = transitiveWithoutPinning.Length > 0
                    ? $"<PackageVersion Include=\"{pkgId}\" Version=\"{version}\" /> is referenced by 0 projects (present transitively in {transitiveWithoutPinning.Length} project(s), but CentralPackageTransitivePinningEnabled is off)"
                    : $"<PackageVersion Include=\"{pkgId}\" Version=\"{version}\" /> is referenced by 0 projects";

                findings.Add(new(UnusedCpmVersion, "fail", true, pkgId, version, shownCpm, line, summary)
                {
                    Reason = transitiveWithoutPinning.Length > 0
                        ? "CentralPackageTransitivePinningEnabled is not enabled, so NuGet ignores this PackageVersion for transitive packages"
                        : "no project in the solution references this package directly or as an active transitive pin",
                    Projects = transitiveWithoutPinning.Length > 0 ? transitiveWithoutPinning : null,
                    Recommendation = $"Remove <PackageVersion Include=\"{pkgId}\" /> from {shownCpm}."
                });
            }
        }
    }

    private static void CheckFanOutBloat(
        IReadOnlyList<ProjectSnapshot> snapshots,
        IReadOnlyList<EvaluatedPackageRef> allEvaluatedRefs,
        string root,
        RealPathCache realPaths,
        Dictionary<string, PackageAssemblyMetadata?> packageMetaCache,
        List<UnusedFinding> findings)
    {
        // Map real project path -> snapshots (per TFM) and direct downstream consumers (ReferenceOutputAssembly != false).
        var snapshotsByProject = snapshots
            .GroupBy(s => s.RealProjectPath, SolutionFolder.PathComparer)
            .ToDictionary(g => g.Key, g => g.ToArray(), SolutionFolder.PathComparer);

        var directDownstreamByProject = new Dictionary<string, List<ProjectSnapshot>>(SolutionFolder.PathComparer);
        foreach (var consumer in snapshots)
        {
            foreach (var projRef in consumer.Eval.ProjectReferences)
            {
                if (string.Equals(projRef.ReferenceOutputAssembly, "false", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(projRef.OutputItemType, "Analyzer", StringComparison.OrdinalIgnoreCase))
                    continue;
                var targetReal = realPaths.Get(projRef.FullPath);
                if (!snapshotsByProject.ContainsKey(targetReal)) continue;
                if (!directDownstreamByProject.TryGetValue(targetReal, out var list))
                {
                    list = [];
                    directDownstreamByProject[targetReal] = list;
                }
                list.Add(consumer);
            }
        }

        // Build solution-wide reverse type adjacency map from LayersInspector edges: (TargetAssembly, TargetType) -> [(SourceAssembly, SourceType)].
        var reverseTypeGraph = new Dictionary<(string Assembly, string Type), List<(string Assembly, string Type)>>(AssemblyTypeComparer.Instance);
        foreach (var snapshot in snapshots)
        {
            if (snapshot.Layers is null) continue;
            foreach (var edge in snapshot.Layers.Edges)
            {
                var target = (edge.TargetAssembly, edge.TargetType);
                if (!reverseTypeGraph.TryGetValue(target, out var callers))
                {
                    callers = [];
                    reverseTypeGraph[target] = callers;
                }
                callers.Add((edge.SourceAssembly, edge.SourceType));
            }
        }

        HashSet<(string LibraryPath, string PackageId)> reported = new(PathAndPackageComparer.Instance);

        foreach (var evalRef in allEvaluatedRefs)
        {
            var library = evalRef.Snapshot;
            var libraryReal = library.RealProjectPath;
            if (reported.Contains((libraryReal, evalRef.PackageAssets.Id))) continue;

            // Only inspect non-packable helper libraries with compiled metadata and at least 2 direct downstream projects.
            if (library.Eval.ExplicitlyPackable) continue;
            if (string.Equals(library.Eval.OutputType, "Exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(library.Eval.OutputType, "WinExe", StringComparison.OrdinalIgnoreCase))
                continue;
            if (library.AssemblyUsage is null || library.Layers is null) continue;
            if (BlocksCompileAndRuntimeFlow(evalRef.PackageRef.PrivateAssets)) continue;
            if (!evalRef.Outcome.IsCodeUsed) continue;

            if (!directDownstreamByProject.TryGetValue(libraryReal, out var rawDownstream)) continue;
            var directDownstream = rawDownstream
                .GroupBy(s => s.RealProjectPath, SolutionFolder.PathComparer)
                .Select(g => g.ToArray())
                .ToArray();
            if (directDownstream.Length < 2) continue;

            // Identify assemblies owned by this package and its exclusive/same-family transitive packages in L.
            var pkgClosure = ExclusivePackageClosure(library.GraphIndex, evalRef.PackageAssets.Id);
            HashSet<string> pkgAssemblies = [with(StringComparer.OrdinalIgnoreCase)];
            foreach (var pkgId in pkgClosure)
            {
                if (!library.Assets.Packages.TryGetValue(pkgId, out var pa)) continue;
                foreach (var asm in PackageAssemblyNames(pa, library.Assets.PackageFolders, packageMetaCache))
                    pkgAssemblies.Add(asm);
            }
            if (pkgAssemblies.Count == 0) continue;

            // Types in L that directly reference any assembly of Pkg (from LayersInspector).
            var directUsersInL = library.Layers.Edges
                .Where(edge => string.Equals(edge.SourceAssembly, library.AssemblyUsage.AssemblyName, StringComparison.OrdinalIgnoreCase)
                    && pkgAssemblies.Contains(edge.TargetAssembly))
                .Select(edge => edge.SourceType)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (directUsersInL.Length == 0) continue;

            // Reverse BFS inside L to find every type in L that reaches directUsersInL.
            var reachingInL = ReverseReachableWithinAssembly(library.Layers.Edges, library.AssemblyUsage.AssemblyName, directUsersInL);
            if (reachingInL.Any(library.AssemblyUsage.ModuleInitializerTypes.Contains)) continue;

            // Only count direct downstream projects that actually receive Pkg (or an exclusive dep) and have a compiled assembly.
            var downstreamReceiving = directDownstream
                .Select(tfms => tfms.Where(d => d.AssemblyUsage is not null && pkgClosure.Any(pkgId => d.Assets.Packages.ContainsKey(pkgId))).ToArray())
                .Where(tfms => tfms.Length > 0)
                .OrderBy(tfms => tfms[0].ShownProject, StringComparer.Ordinal)
                .ToArray();
            if (downstreamReceiving.Length < 2) continue;

            // Solution-wide reverse reachability from all (L.AssemblyName, t) for t in reachingInL.
            var reachingAssemblies = ReverseReachableAssemblies(reverseTypeGraph, library.AssemblyUsage.AssemblyName, reachingInL);

            List<ProjectSnapshot> usingDownstream = [];
            List<ProjectSnapshot> leakedDownstream = [];

            foreach (var tfms in downstreamReceiving)
            {
                var reachedByCode = tfms.Any(d =>
                    reachingAssemblies.Contains(d.AssemblyUsage!.AssemblyName)
                    || pkgAssemblies.Any(d.AssemblyUsage!.ReferencedAssemblies.Contains));
                if (reachedByCode) usingDownstream.Add(tfms[0]);
                else leakedDownstream.Add(tfms[0]);
            }

            // Flag when ONLY 1 of K direct downstream projects reaches L's callers of Pkg, leaking Pkg to the other K-1.
            if (usingDownstream.Count != 1 || leakedDownstream.Count == 0) continue;

            // Do not recommend moving L's callers into the single direct consumer if any other assembly
            // reaches those callers in L on a path that does not go through that sole consumer.
            var usingProjectReal = usingDownstream[0].RealProjectPath;
            HashSet<string> soleUserAssemblies = [with(StringComparer.OrdinalIgnoreCase)];
            foreach (var tfms in downstreamReceiving)
            {
                if (SolutionFolder.PathComparer.Equals(tfms[0].RealProjectPath, usingProjectReal))
                    foreach (var d in tfms) soleUserAssemblies.Add(d.AssemblyUsage!.AssemblyName);
            }
            var bypassingAssemblies = ReverseReachableAssemblies(
                reverseTypeGraph, library.AssemblyUsage.AssemblyName, reachingInL, stopAssemblies: soleUserAssemblies);
            if (bypassingAssemblies.Count > 0) continue;

            reported.Add((libraryReal, evalRef.PackageAssets.Id));

            // Compute exact leaked packages (packages in Pkg's closure that disappear from leaked downstream if (L, Pkg) is removed).
            SortedSet<string> leakedPackages = new(StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<string>? sampleWhyPath = null;

            foreach (var leaked in leakedDownstream)
            {
                var nodeId = FindLibraryNodeId(leaked.Assets.Graph, libraryReal, library.AssemblyUsage.AssemblyName, realPaths);
                var withoutEdge = nodeId is null
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : ReachableWithoutEdge(leaked.GraphIndex, nodeId, evalRef.PackageAssets.Id);
                foreach (var pkgId in pkgClosure)
                {
                    if (!leaked.Assets.Packages.TryGetValue(pkgId, out var pa)) continue;
                    if (nodeId is null || !withoutEdge.Contains(pkgId))
                        leakedPackages.Add($"{pa.Id}/{pa.Version}");
                }
                if (sampleWhyPath is null)
                {
                    var trace = GraphQueries.Explain(leaked.Assets.Graph, evalRef.PackageAssets.Id);
                    if (trace.Found)
                        sampleWhyPath = FormatWhyPath(trace.Path, root);
                }
            }

            if (leakedPackages.Count == 0)
                leakedPackages.Add($"{evalRef.PackageAssets.Id}/{evalRef.PackageAssets.Version}");

            var soleUser = usingDownstream[0].ShownProject;
            var leakedNames = leakedDownstream.Select(d => d.ShownProject).ToArray();
            var sampleTypes = directUsersInL.Length <= 5
                ? string.Join(", ", directUsersInL)
                : $"{string.Join(", ", directUsersInL.Take(5))} (+{directUsersInL.Length - 5} more)";
            var summary = $"{evalRef.PackageAssets.Id}/{evalRef.PackageAssets.Version} in {library.ShownProject} ({sampleTypes}) is only reached by 1 of {downstreamReceiving.Length} downstream projects ({soleUser}), leaking {leakedPackages.Count} package(s) into {string.Join(", ", leakedNames)}";

            findings.Add(new(FanOutBloat, "fail", true, evalRef.PackageAssets.Id, evalRef.PackageAssets.Version,
                evalRef.ShownDefiningFile, evalRef.DefiningLine, summary)
            {
                Project = library.ShownProject,
                Reason = $"only {Path.GetFileNameWithoutExtension(soleUser)} reaches {sampleTypes}",
                UsedCount = 1,
                TotalCount = downstreamReceiving.Length,
                UsedBy = [soleUser],
                UnusedBy = leakedNames,
                LibraryTypes = directUsersInL,
                LeakedPackages = leakedPackages.ToArray(),
                WhyPath = sampleWhyPath,
                Recommendation = $"Move {sampleTypes} and <PackageReference Include=\"{evalRef.PackageAssets.Id}\" /> from {library.ShownProject} to {soleUser} (or split a dedicated helper library)."
            });
        }
    }

    private static void CheckSdkAndTransitiveBloat(
        IReadOnlyList<ProjectSnapshot> snapshots,
        string root,
        string repoRoot,
        RealPathCache realPaths,
        XmlLocationCache xmlCache,
        List<UnusedFinding> findings)
    {
        // 4a. Broad MSTest.Sdk extension profile: <TestingExtensionsProfile>AllMicrosoft</TestingExtensionsProfile>.
        var allMicrosoftProjects = snapshots
            .Where(s => s.Eval.UsingMsTestSdk
                && string.Equals(s.Eval.TestingExtensionsProfile, "AllMicrosoft", StringComparison.OrdinalIgnoreCase))
            .GroupBy(s => s.RealProjectPath, SolutionFolder.PathComparer)
            .Select(g => g.First())
            .OrderBy(s => s.ShownProject, StringComparer.Ordinal)
            .ToArray();

        if (allMicrosoftProjects.Length > 0)
        {
            var (profileFile, profileLine) = xmlCache.FindPropertyLocation(allMicrosoftProjects[0].Eval.ProjectPath, repoRoot, "TestingExtensionsProfile", "AllMicrosoft");
            var shownProfileFile = profileFile is not null ? SolutionFolder.Shown(profileFile, root) : allMicrosoftProjects[0].ShownProject;

            SortedSet<string> extraInjected = new(StringComparer.OrdinalIgnoreCase);
            foreach (var snapshot in allMicrosoftProjects)
            {
                foreach (var pkgRef in snapshot.Eval.PackageReferences)
                {
                    if (!string.Equals(pkgRef.Sdk, "MSTest", StringComparison.OrdinalIgnoreCase)) continue;
                    if (DefaultMsTestSdkExtensions.Contains(pkgRef.Id)) continue;
                    if (snapshot.Assets.Packages.TryGetValue(pkgRef.Id, out var pa))
                        extraInjected.Add($"{pa.Id}/{pa.Version}");
                    else
                        extraInjected.Add(pkgRef.Id);
                }
            }

            var projNames = allMicrosoftProjects.Select(s => s.ShownProject).ToArray();
            var summary = $"TestingExtensionsProfile=AllMicrosoft injects {extraInjected.Count} extra MSTest extension package(s) into {projNames.Length} test project(s)";
            findings.Add(new(SdkProfileBloat, "fail", true, "TestingExtensionsProfile=AllMicrosoft", "",
                shownProfileFile, profileLine, summary)
            {
                BloatKind = "all-microsoft-profile",
                Reason = "AllMicrosoft enables CrashDump, Fakes, HangDump, HotReload, Retry, HtmlReport, AzureDevOpsReport, and GitHubActionsReport in every test project",
                Projects = projNames,
                InjectedPackages = extraInjected.ToArray(),
                Recommendation = $"Remove <TestingExtensionsProfile>AllMicrosoft</TestingExtensionsProfile> from {shownProfileFile} and opt in only to required extensions."
            });
        }

        // 4b. Transitive bloat (telemetry, Fakes, OS-specific on platform-neutral TFM, and older-TFM assets — all advisory).
        var bloatGroups = new Dictionary<(string BloatKind, string Package, string Version, string? AssetTfm), BloatAccumulator>();

        foreach (var snapshot in snapshots)
        {
            var graph = snapshot.Assets.Graph;
            var directIds = graph.Edges
                .Where(e => e.From == graph.RootId)
                .Select(e => e.To)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var globalById = snapshot.Eval.GlobalPackageReferences
                .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            HashSet<string> userDeclaredDirectIds = [with(StringComparer.OrdinalIgnoreCase)];
            foreach (var pkgRef in snapshot.Eval.PackageReferences)
            {
                var effectiveDefining = ResolveEffectiveDefiningFile(pkgRef, globalById, out _);
                if (ClassifyOrigin(pkgRef, effectiveDefining, snapshot.RealProjectPath, repoRoot, realPaths) != RefOrigin.Sdk)
                    userDeclaredDirectIds.Add(pkgRef.Id);
            }

            var projMajor = ParseDotNetMajor(graph.Framework);
            var isPlatformNeutral = !graph.Framework.Contains('-', StringComparison.Ordinal);

            foreach (var node in graph.Nodes)
            {
                if (!string.Equals(node.Kind, "package", StringComparison.OrdinalIgnoreCase)) continue;
                if (!snapshot.Assets.Packages.TryGetValue(node.Id, out var pkgAssets)) continue;

                var isDirect = directIds.Contains(node.Id);
                var isUserDeclaredDirect = userDeclaredDirectIds.Contains(node.Id);
                var olderTfm = projMajor >= 10 ? FindOlderAssetTfm(pkgAssets, projMajor) : null;

                string? bloatKind = null;
                string? reason = null;

                if (!isUserDeclaredDirect
                    && (string.Equals(node.Id, "Microsoft.Testing.Extensions.Telemetry", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(node.Id, "Microsoft.ApplicationInsights", StringComparison.OrdinalIgnoreCase)
                        || node.Id.StartsWith("Microsoft.ApplicationInsights.", StringComparison.OrdinalIgnoreCase)))
                {
                    bloatKind = "telemetry";
                    reason = "telemetry / Application Insights package in dependency graph";
                }
                else if (!isUserDeclaredDirect
                    && (string.Equals(node.Id, "Microsoft.QualityTools.Testing.Fakes", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(node.Id, "Microsoft.Testing.Extensions.Fakes", StringComparison.OrdinalIgnoreCase)))
                {
                    bloatKind = "fakes";
                    reason = "Microsoft Fakes testing extension pulls legacy Windows instrumentation and permissions packages";
                }
                else if (!isDirect && isPlatformNeutral && IsOsSpecificTransitive(pkgAssets))
                {
                    bloatKind = "os-specific";
                    reason = $"Windows/OS-specific transitive package in platform-neutral {graph.Framework} project"
                        + (olderTfm is null ? "" : $" (assets target {olderTfm})");
                }
                else if (!isDirect && olderTfm is not null)
                {
                    bloatKind = "older-tfm";
                    reason = $"transitive package selects older {olderTfm} assets in {graph.Framework} project";
                }

                if (bloatKind is null) continue;

                var key = (bloatKind, node.Id, node.Version, olderTfm);
                if (!bloatGroups.TryGetValue(key, out var acc))
                {
                    var trace = GraphQueries.Explain(graph, node.Id);
                    var whyPath = trace.Found ? FormatWhyPath(trace.Path, root) : null;
                    acc = new(reason!, whyPath, graph.Framework)
                    {
                        MtpTelemetryVersion = bloatKind == "telemetry" ? FindMtpTelemetryVersion(node.Id, node.Version, whyPath) : null
                    };
                    bloatGroups[key] = acc;
                }
                else if (bloatKind == "telemetry" && acc.MtpTelemetryVersion is null)
                {
                    var trace = GraphQueries.Explain(graph, node.Id);
                    if (trace.Found)
                        acc.MtpTelemetryVersion = FindMtpTelemetryVersion(node.Id, node.Version, FormatWhyPath(trace.Path, root));
                }
                acc.Projects.Add(snapshot.ShownProject);
            }
        }

        foreach (var (key, acc) in bloatGroups
            .OrderBy(pair => pair.Key.BloatKind, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Package, StringComparer.OrdinalIgnoreCase))
        {
            var affected = acc.Projects.ToArray();
            var suffix = affected.Length == 1 ? affected[0] : $"{affected.Length} projects";
            var tfmTag = key.AssetTfm is null ? "" : $" [{key.AssetTfm}]";
            var summary = $"{key.Package}/{key.Version}{tfmTag} ({key.BloatKind}) in {suffix}";
            var mtpTelemetryVersion = acc.MtpTelemetryVersion;
            var recommendation = key.BloatKind switch
            {
                "telemetry" when mtpTelemetryVersion is not null =>
                    $"Prune Microsoft.Testing.Extensions.Telemetry with <PrunePackageReference Include=\"Microsoft.Testing.Extensions.Telemetry\" Version=\"{mtpTelemetryVersion}\" />, or forbid it with `ref check --forbid-package`.",
                "telemetry" => "Remove the owning telemetry dependency, or forbid it with `ref check --forbid-package`.",
                "fakes" => "Remove TestingExtensionsProfile=AllMicrosoft or disable Microsoft.Testing.Extensions.Fakes, or forbid it with `ref check --forbid-package`.",
                "os-specific" => "Inspect the why chain to replace the owning dependency, or forbid it with `ref check --forbid-package`.",
                _ => "Inspect the why chain to see whether updating the owning dependency moves to a newer TFM."
            };

            findings.Add(new(TransitiveBloat, "advisory", false, key.Package, key.Version,
                affected[0], 0, summary)
            {
                Project = affected.Length == 1 ? affected[0] : null,
                Framework = acc.SampleFramework,
                BloatKind = key.BloatKind,
                AssetFramework = key.AssetTfm,
                Reason = acc.Reason,
                WhyPath = acc.WhyPath,
                Projects = affected,
                Recommendation = recommendation
            });
        }
    }

    private static string? FindMtpTelemetryVersion(string package, string version, IReadOnlyList<string>? whyPath)
    {
        const string mtpTelemetry = "Microsoft.Testing.Extensions.Telemetry";
        if (string.Equals(package, mtpTelemetry, StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrEmpty(version) ? "..." : version;
        if (whyPath is null) return null;
        foreach (var step in whyPath)
        {
            if (string.Equals(step, mtpTelemetry, StringComparison.OrdinalIgnoreCase))
                return "...";
            if (step.StartsWith(mtpTelemetry + "/", StringComparison.OrdinalIgnoreCase))
                return step[(mtpTelemetry.Length + 1)..];
        }
        return null;
    }

    private static async Task<List<ProjectEvaluation>> EvaluateAllProjectsAsync(
        IReadOnlyList<string> projects,
        string? configuration,
        string? frameworkFilter,
        string repoRoot,
        XmlLocationCache xmlCache,
        Func<string, IReadOnlyList<string>, TimeSpan, Task<ProcessResult>> start,
        CancellationToken cancellationToken)
    {
        using var slots = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount, 1, 8));
        var tasks = projects.Select(project => EvaluateProjectAsync(project, configuration, frameworkFilter, repoRoot, xmlCache, start, slots, cancellationToken)).ToArray();
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.SelectMany(list => list).ToList();
    }

    private static async Task<IReadOnlyList<ProjectEvaluation>> EvaluateProjectAsync(
        string project,
        string? configuration,
        string? frameworkFilter,
        string repoRoot,
        XmlLocationCache xmlCache,
        Func<string, IReadOnlyList<string>, TimeSpan, Task<ProcessResult>> start,
        SemaphoreSlim slots,
        CancellationToken cancellationToken)
    {
        var outer = await EvaluateSingleTargetAsync(project, configuration, null, repoRoot, xmlCache, start, slots, cancellationToken).ConfigureAwait(false);
        if (outer.MultiTargetFrameworks.Count == 0)
        {
            if (frameworkFilter is not null && !string.Equals(outer.Framework, frameworkFilter, StringComparison.OrdinalIgnoreCase))
                return [];
            return [outer];
        }

        var selectedFrameworks = frameworkFilter is null
            ? outer.MultiTargetFrameworks
            : outer.MultiTargetFrameworks.Where(tfm => string.Equals(tfm, frameworkFilter, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (selectedFrameworks.Count == 0) return [];

        var innerTasks = selectedFrameworks.Select(tfm =>
            EvaluateSingleTargetAsync(project, configuration, tfm, repoRoot, xmlCache, start, slots, cancellationToken)).ToArray();
        return await Task.WhenAll(innerTasks).ConfigureAwait(false);
    }

    private static async Task<ProjectEvaluation> EvaluateSingleTargetAsync(
        string project,
        string? configuration,
        string? framework,
        string repoRoot,
        XmlLocationCache xmlCache,
        Func<string, IReadOnlyList<string>, TimeSpan, Task<ProcessResult>> start,
        SemaphoreSlim slots,
        CancellationToken cancellationToken)
    {
        List<string> arguments =
        [
            "msbuild", project, "-nologo", "-v:q", "-nr:false",
            "-getProperty:ProjectAssetsFile,MSBuildProjectExtensionsPath,TargetPath,TargetFramework,TargetFrameworks,RuntimeIdentifier,ManagePackageVersionsCentrally,CentralPackageTransitivePinningEnabled,DirectoryPackagesPropsPath,IsPackable,IncludeBuildOutput,PackAsTool,UsingMSTestSdk,TestingExtensionsProfile,OutputType",
            "-getItem:PackageReference,GlobalPackageReference,PackageVersion,ProjectReference,Compile,Using"
        ];
        if (configuration is not null) arguments.Add("-p:Configuration=" + configuration);
        if (framework is not null) arguments.Add("-p:TargetFramework=" + framework);

        await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        ProcessResult result;
        try { result = await start("dotnet", arguments, TimeSpan.FromMinutes(5)).ConfigureAwait(false); }
        finally { slots.Release(); }

        if (result.ExitCode != 0)
            throw new InspectionException("evaluation-failed",
                $"MSBuild could not evaluate '{project}':\n{SolutionFolder.LastLines(result.Output + "\n" + result.Error, 15)}", project);

        try
        {
            using var doc = JsonDocument.Parse(result.Output);
            var props = doc.RootElement.GetProperty("Properties");
            var directory = Path.GetDirectoryName(project)!;

            var singleTfm = SolutionFolder.Text(props, "TargetFramework") ?? "";
            var multiTfms = framework is not null || singleTfm.Length > 0
                ? []
                : (SolutionFolder.Text(props, "TargetFrameworks") ?? "")
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var assetsProp = SolutionFolder.Text(props, "ProjectAssetsFile");
            if (string.IsNullOrWhiteSpace(assetsProp))
            {
                var ext = SolutionFolder.Text(props, "MSBuildProjectExtensionsPath");
                assetsProp = string.IsNullOrWhiteSpace(ext) ? Path.Combine(directory, "obj", "project.assets.json") : Path.Combine(ext, "project.assets.json");
            }
            var assetsPath = Path.GetFullPath(assetsProp, directory);
            var targetPathRaw = SolutionFolder.Text(props, "TargetPath") ?? "";
            var targetPath = string.IsNullOrWhiteSpace(targetPathRaw) ? "" : Path.GetFullPath(targetPathRaw, directory);
            var dirPkgPropsRaw = SolutionFolder.Text(props, "DirectoryPackagesPropsPath");
            var dirPkgProps = string.IsNullOrWhiteSpace(dirPkgPropsRaw) ? null : Path.GetFullPath(dirPkgPropsRaw, directory);

            List<EvaluatedPackageReference> pkgRefs = [];
            List<EvaluatedGlobalPackageReference> globalPkgRefs = [];
            List<EvaluatedPackageVersion> pkgVersions = [];
            List<EvaluatedProjectReference> projRefs = [];
            List<string> compileFiles = [];
            HashSet<string> globalUsings = [with(StringComparer.Ordinal)];
            Dictionary<string, string> globalAliases = [with(StringComparer.Ordinal)];

            if (doc.RootElement.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Object)
            {
                if (items.TryGetProperty("PackageReference", out var prArray) && prArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in prArray.EnumerateArray())
                    {
                        var id = SolutionFolder.Text(item, "Identity");
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        pkgRefs.Add(new(
                            id,
                            SolutionFolder.Text(item, "VersionOverride") ?? "",
                            SolutionFolder.Text(item, "PrivateAssets") ?? "",
                            SolutionFolder.Text(item, "IncludeAssets") ?? "",
                            SolutionFolder.Text(item, "ExcludeAssets") ?? "",
                            SolutionFolder.Text(item, "GeneratePathProperty") ?? "",
                            SolutionFolder.Text(item, "IsImplicitlyDefined") ?? "",
                            SolutionFolder.Text(item, "Sdk") ?? "",
                            SolutionFolder.Text(item, "DefiningProjectFullPath") ?? project));
                    }
                }

                if (items.TryGetProperty("GlobalPackageReference", out var gprArray) && gprArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in gprArray.EnumerateArray())
                    {
                        var id = SolutionFolder.Text(item, "Identity");
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        globalPkgRefs.Add(new(
                            id,
                            SolutionFolder.Text(item, "DefiningProjectFullPath") ?? project));
                    }
                }

                if (items.TryGetProperty("PackageVersion", out var pvArray) && pvArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in pvArray.EnumerateArray())
                    {
                        var id = SolutionFolder.Text(item, "Identity");
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        pkgVersions.Add(new(
                            id,
                            SolutionFolder.Text(item, "Version") ?? "",
                            SolutionFolder.Text(item, "DefiningProjectFullPath") ?? ""));
                    }
                }

                if (items.TryGetProperty("ProjectReference", out var projRefArray) && projRefArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in projRefArray.EnumerateArray())
                    {
                        var full = SolutionFolder.Text(item, "FullPath") ?? SolutionFolder.Text(item, "Identity");
                        if (string.IsNullOrWhiteSpace(full)) continue;
                        projRefs.Add(new(
                            Path.GetFullPath(full, directory),
                            SolutionFolder.Text(item, "ReferenceOutputAssembly") ?? "",
                            SolutionFolder.Text(item, "OutputItemType") ?? ""));
                    }
                }

                if (items.TryGetProperty("Compile", out var compileArray) && compileArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in compileArray.EnumerateArray())
                    {
                        var full = SolutionFolder.Text(item, "FullPath") ?? SolutionFolder.Text(item, "Identity");
                        if (!string.IsNullOrWhiteSpace(full) && full.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                            compileFiles.Add(Path.GetFullPath(full, directory));
                    }
                }

                if (items.TryGetProperty("Using", out var usingArray) && usingArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in usingArray.EnumerateArray())
                    {
                        var ns = SolutionFolder.Text(item, "Identity");
                        if (string.IsNullOrWhiteSpace(ns)) continue;
                        if (string.Equals(SolutionFolder.Text(item, "Static"), "true", StringComparison.OrdinalIgnoreCase)) continue;
                        var alias = SolutionFolder.Text(item, "Alias");
                        if (!string.IsNullOrWhiteSpace(alias)) globalAliases[alias] = ns;
                        else globalUsings.Add(ns);
                    }
                }
            }

            var isPackable = string.Equals(SolutionFolder.Text(props, "IsPackable"), "true", StringComparison.OrdinalIgnoreCase);
            var explicitlyPackable = isPackable && xmlCache.HasExplicitPackableDeclaration(project, repoRoot);

            return new(
                project,
                assetsPath,
                targetPath,
                framework ?? singleTfm,
                multiTfms,
                SolutionFolder.Text(props, "RuntimeIdentifier") ?? "",
                string.Equals(SolutionFolder.Text(props, "ManagePackageVersionsCentrally"), "true", StringComparison.OrdinalIgnoreCase),
                string.Equals(SolutionFolder.Text(props, "CentralPackageTransitivePinningEnabled"), "true", StringComparison.OrdinalIgnoreCase),
                dirPkgProps,
                explicitlyPackable,
                SolutionFolder.Text(props, "IncludeBuildOutput") ?? "",
                string.Equals(SolutionFolder.Text(props, "PackAsTool"), "true", StringComparison.OrdinalIgnoreCase),
                string.Equals(SolutionFolder.Text(props, "UsingMSTestSdk"), "true", StringComparison.OrdinalIgnoreCase),
                SolutionFolder.Text(props, "TestingExtensionsProfile") ?? "",
                SolutionFolder.Text(props, "OutputType") ?? "Library",
                pkgRefs,
                globalPkgRefs,
                pkgVersions,
                projRefs,
                compileFiles,
                globalUsings,
                globalAliases);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InspectionException("evaluation-failed",
                $"MSBuild evaluation output for '{project}' could not be parsed:\n{SolutionFolder.LastLines(result.Output + "\n" + result.Error, 15)}", project);
        }
    }

    private static string ResolveEffectiveDefiningFile(
        EvaluatedPackageReference pkgRef,
        Dictionary<string, EvaluatedGlobalPackageReference> globalById,
        out bool isGlobalRef)
    {
        isGlobalRef = false;
        if (globalById.TryGetValue(pkgRef.Id, out var globalRef)
            && (pkgRef.DefiningFile.EndsWith("NuGet.targets", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(pkgRef.DefiningFile)))
        {
            isGlobalRef = true;
            return globalRef.DefiningFile;
        }
        return pkgRef.DefiningFile;
    }

    private static RefOrigin ClassifyOrigin(EvaluatedPackageReference pkgRef, string definingFile, string realProjectPath, string repoRoot, RealPathCache realPaths)
    {
        if (string.Equals(pkgRef.IsImplicitlyDefined, "true", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(pkgRef.Sdk))
            return RefOrigin.Sdk;
        if (string.IsNullOrWhiteSpace(definingFile))
            return RefOrigin.Project;
        var realDefining = realPaths.Get(definingFile);
        if (SolutionFolder.PathComparer.Equals(realDefining, realProjectPath))
            return RefOrigin.Project;
        return SolutionFolder.IsWithin(realDefining, repoRoot) ? RefOrigin.SharedProps : RefOrigin.Sdk;
    }

    private static string DescribeSdkSource(EvaluatedPackageReference pkgRef, string definingFile, ProjectEvaluation eval)
    {
        if (string.Equals(pkgRef.Sdk, "MSTest", StringComparison.OrdinalIgnoreCase)
            || definingFile.Contains("mstest.sdk", StringComparison.OrdinalIgnoreCase))
        {
            var profile = string.IsNullOrWhiteSpace(eval.TestingExtensionsProfile) ? "Default" : eval.TestingExtensionsProfile;
            return $"MSTest.Sdk (TestingExtensionsProfile={profile})";
        }
        if (definingFile.Contains("ancplua.net.sdk", StringComparison.OrdinalIgnoreCase))
            return "ANcpLua.NET.Sdk";
        if (!string.IsNullOrWhiteSpace(pkgRef.Sdk))
            return pkgRef.Sdk;
        if (definingFile.Contains("NuGet.targets", StringComparison.OrdinalIgnoreCase) || definingFile.Contains("/sdk/", StringComparison.OrdinalIgnoreCase))
            return ".NET SDK";
        return Path.GetFileName(definingFile);
    }

    private static IReadOnlyList<string> PackageAssemblyNames(
        PackageAssetInfo assets,
        IReadOnlyCollection<string> packageFolders,
        Dictionary<string, PackageAssemblyMetadata?> cache)
    {
        HashSet<string> names = [with(StringComparer.OrdinalIgnoreCase)];
        IEnumerable<string> candidates = assets.CompileAssets
            .Concat(assets.RuntimeAssets)
            .Concat(assets.RuntimeTargetAssets.Where(path => !path.Contains("/native/", StringComparison.OrdinalIgnoreCase)));

        foreach (var relative in candidates)
        {
            if (!relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
            var meta = ReadPackageDllMetadata(assets.LibraryPath, relative, packageFolders, cache);
            if (meta is not null) names.Add(meta.AssemblyName);
            else names.Add(Path.GetFileNameWithoutExtension(relative));
        }
        return names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IEnumerable<PackageAssetInfo> ExclusiveTransitivePackages(
        string rootPackageId,
        IReadOnlyList<string> transitivePackages,
        HashSet<string> reachableWithoutPkg,
        TargetAssetsSnapshot snapshot)
    {
        foreach (var transId in transitivePackages)
        {
            if (reachableWithoutPkg.Contains(transId) && !IsSamePackageFamily(rootPackageId, transId)) continue;
            if (snapshot.Packages.TryGetValue(transId, out var transAssets))
                yield return transAssets;
        }
    }

    private static IReadOnlyList<ConditionalAttributeType> CollectConditionalAttributes(
        PackageAssetInfo pkgAssets,
        IReadOnlyList<string> transitivePackages,
        HashSet<string> reachableWithoutPkg,
        TargetAssetsSnapshot snapshot,
        Dictionary<string, PackageAssemblyMetadata?> cache)
    {
        List<ConditionalAttributeType> found = [];
        void ScanPackage(PackageAssetInfo info)
        {
            foreach (var compileAsset in info.CompileAssets)
            {
                if (!compileAsset.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                var meta = ReadPackageDllMetadata(info.LibraryPath, compileAsset, snapshot.PackageFolders, cache);
                if (meta is not null && meta.ConditionalAttributes.Count > 0)
                    found.AddRange(meta.ConditionalAttributes);
            }
        }

        ScanPackage(pkgAssets);
        foreach (var transAssets in ExclusiveTransitivePackages(pkgAssets.Id, transitivePackages, reachableWithoutPkg, snapshot))
            ScanPackage(transAssets);
        return found;
    }

    private static PackageAssemblyMetadata? ReadPackageDllMetadata(
        string? libraryPath,
        string relativeAsset,
        IReadOnlyCollection<string> packageFolders,
        Dictionary<string, PackageAssemblyMetadata?> cache)
    {
        var full = ResolvePackageFile(libraryPath, relativeAsset, packageFolders);
        if (full is null) return null;
        if (cache.TryGetValue(full, out var cached)) return cached;
        var metadata = AssemblyUsageInspector.TryReadPackageAssembly(full);
        cache[full] = metadata;
        return metadata;
    }

    private static string? ResolvePackageFile(string? libraryPath, string relativeAsset, IReadOnlyCollection<string> packageFolders)
    {
        if (string.IsNullOrWhiteSpace(libraryPath)) return null;
        var relLib = libraryPath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var relAsset = relativeAsset.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        foreach (var folder in packageFolders)
        {
            var candidate = Path.Combine(folder, relLib, relAsset);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static CompiledSources LoadCompiledSources(ProjectEvaluation eval, string root, Dictionary<string, CompiledSources> cache)
    {
        var key = eval.ProjectPath + "|" + eval.Framework;
        if (cache.TryGetValue(key, out var cached)) return cached;
        List<ConditionalAttributeScanner.SourceFile> parsed = [];
        List<UnreadSource> unread = [];
        foreach (var file in eval.CompileFiles.Distinct(SolutionFolder.PathComparer).Order(StringComparer.Ordinal))
        {
            try
            {
                parsed.Add(new(SolutionFolder.Shown(file, root), new CSharpText(File.ReadAllText(file))));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                unread.Add(new(SolutionFolder.Shown(file, root), file, error.Message));
            }
        }
        return cache[key] = new(parsed, unread);
    }

    private static string? FindActiveAnalyzerAsset(
        PackageAssetInfo pkgAssets,
        IReadOnlyList<string> transitivePackages,
        HashSet<string> reachableWithoutPkg,
        TargetAssetsSnapshot snapshot)
    {
        static string? OwnAnalyzer(PackageAssetInfo info)
            => info.AnalyzerAssets.FirstOrDefault(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                ?? info.PackageAnalyzerFiles.FirstOrDefault();

        if (OwnAnalyzer(pkgAssets) is { } direct) return direct;
        foreach (var transAssets in ExclusiveTransitivePackages(pkgAssets.Id, transitivePackages, reachableWithoutPkg, snapshot))
            if (OwnAnalyzer(transAssets) is { } trans)
                return $"{transAssets.Id}: {trans}";
        return null;
    }

    private static string? FindFunctionalBuildAsset(
        PackageAssetInfo pkgAssets,
        IReadOnlyList<string> transitivePackages,
        HashSet<string> reachableWithoutPkg,
        TargetAssetsSnapshot snapshot,
        Dictionary<string, bool> cache,
        bool includeBuild,
        bool includeBuildTransitive)
    {
        bool AssetIncluded(string asset, bool isTransitivePackage)
        {
            if (asset.StartsWith("buildTransitive/", StringComparison.OrdinalIgnoreCase))
                return includeBuildTransitive;
            if (asset.StartsWith("build/", StringComparison.OrdinalIgnoreCase)
                || asset.StartsWith("buildMultiTargeting/", StringComparison.OrdinalIgnoreCase))
                return !isTransitivePackage && includeBuild;
            return includeBuild || includeBuildTransitive;
        }

        string? OwnBuild(PackageAssetInfo info, bool isTransitivePackage)
        {
            foreach (var asset in info.BuildAssets.Concat(info.BuildMultiTargetingAssets))
            {
                if (!AssetIncluded(asset, isTransitivePackage)) continue;
                var full = ResolvePackageFile(info.LibraryPath, asset, snapshot.PackageFolders);
                if (full is null) return asset; // Cannot read on disk -> assume active, never false-positive unused.
                if (IsFunctionalMsBuildFile(full, cache)) return asset;
            }
            return null;
        }

        if (OwnBuild(pkgAssets, isTransitivePackage: false) is { } direct) return direct;
        foreach (var transAssets in ExclusiveTransitivePackages(pkgAssets.Id, transitivePackages, reachableWithoutPkg, snapshot))
            if (OwnBuild(transAssets, isTransitivePackage: true) is { } trans)
                return $"{transAssets.Id}: {trans}";
        return null;
    }

    // Distinguishes real functional MSBuild props/targets from pure TFM-deprecation warning shells
    // (such as NETStandardCompatError_* targets shipped in older Microsoft.Extensions.* packages).
    private static bool IsFunctionalMsBuildFile(string path, Dictionary<string, bool> cache)
    {
        if (cache.TryGetValue(path, out var cached)) return cached;
        var result = true;
        if (SolutionFolder.TryLoadXml(path) is { } doc)
        {
            var children = doc.Root?.Elements().ToArray() ?? [];
            if (children.Length == 0)
            {
                result = false;
            }
            else if (children.All(el =>
                string.Equals(el.Name.LocalName, "Target", StringComparison.OrdinalIgnoreCase)
                && (el.Attribute("Name")?.Value.StartsWith("NETStandardCompatError_", StringComparison.OrdinalIgnoreCase) == true)))
            {
                result = false;
            }
        }
        cache[path] = result;
        return result;
    }

    private static string? FindNativeRuntimeAsset(
        PackageAssetInfo pkgAssets,
        IReadOnlyList<string> transitivePackages,
        HashSet<string> reachableWithoutPkg,
        TargetAssetsSnapshot snapshot)
    {
        static string? OwnNative(PackageAssetInfo info)
            => info.NativeAssets.FirstOrDefault()
                ?? info.RuntimeTargetAssets.FirstOrDefault(path => path.Contains("/native/", StringComparison.OrdinalIgnoreCase));

        if (OwnNative(pkgAssets) is { } direct) return direct;
        foreach (var transAssets in ExclusiveTransitivePackages(pkgAssets.Id, transitivePackages, reachableWithoutPkg, snapshot))
            if (OwnNative(transAssets) is { } trans)
                return $"{transAssets.Id}: {trans}";
        return null;
    }

    private static IReadOnlyList<string> ReachablePackagesFrom(GraphIndex graph, string startPackage)
    {
        HashSet<string> visited = [with(StringComparer.OrdinalIgnoreCase), startPackage];
        Queue<string> queue = new([startPackage]);
        List<string> result = [];

        while (queue.TryDequeue(out var current))
        {
            if (!graph.Outgoing.TryGetValue(current, out var edges)) continue;
            foreach (var edge in edges)
            {
                if (!graph.NodesById.TryGetValue(edge.To, out var target)) continue;
                if (!string.Equals(target.Kind, "package", StringComparison.OrdinalIgnoreCase)) continue;
                if (visited.Add(edge.To))
                {
                    result.Add(edge.To);
                    queue.Enqueue(edge.To);
                }
            }
        }
        return result;
    }

    private static HashSet<string> ReachableWithoutDirectEdge(GraphIndex graph, string excludedDirectId)
        => ReachableWithoutEdge(graph, graph.RootId, excludedDirectId);

    private static HashSet<string> ReachableWithoutEdge(GraphIndex graph, string skipFrom, string skipTo)
    {
        HashSet<string> visited = [with(StringComparer.OrdinalIgnoreCase), graph.RootId];
        Queue<string> queue = new([graph.RootId]);

        while (queue.TryDequeue(out var current))
        {
            if (!graph.Outgoing.TryGetValue(current, out var edges)) continue;
            foreach (var edge in edges)
            {
                if (string.Equals(edge.From, skipFrom, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(edge.To, skipTo, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (visited.Add(edge.To))
                    queue.Enqueue(edge.To);
            }
        }
        return visited;
    }

    private static HashSet<string> ExclusivePackageClosure(GraphIndex graph, string pkgId)
    {
        var without = ReachableWithoutDirectEdge(graph, pkgId);
        HashSet<string> closure = [with(StringComparer.OrdinalIgnoreCase), pkgId];
        foreach (var trans in ReachablePackagesFrom(graph, pkgId))
        {
            if (!without.Contains(trans) || IsSamePackageFamily(pkgId, trans))
                closure.Add(trans);
        }
        return closure;
    }

    private static HashSet<string> ReverseReachableWithinAssembly(
        IReadOnlyList<LayerEdge> edges,
        string assemblyName,
        IReadOnlyList<string> seeds)
    {
        var reverse = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var edge in edges)
        {
            if (!string.Equals(edge.SourceAssembly, assemblyName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(edge.TargetAssembly, assemblyName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!reverse.TryGetValue(edge.TargetType, out var list))
            {
                list = [];
                reverse[edge.TargetType] = list;
            }
            list.Add(edge.SourceType);
        }

        HashSet<string> visited = [with(StringComparer.Ordinal)];
        Queue<string> queue = new();
        foreach (var seed in seeds)
            if (visited.Add(seed)) queue.Enqueue(seed);

        while (queue.TryDequeue(out var current))
        {
            if (!reverse.TryGetValue(current, out var callers)) continue;
            foreach (var caller in callers)
                if (visited.Add(caller)) queue.Enqueue(caller);
        }
        return visited;
    }

    private static HashSet<string> ReverseReachableAssemblies(
        Dictionary<(string Assembly, string Type), List<(string Assembly, string Type)>> reverseTypeGraph,
        string libraryAssembly,
        HashSet<string> libraryTypes,
        HashSet<string>? stopAssemblies = null)
    {
        HashSet<(string Assembly, string Type)> visited = new(AssemblyTypeComparer.Instance);
        Queue<(string Assembly, string Type)> queue = new();
        foreach (var type in libraryTypes)
        {
            var seed = (libraryAssembly, type);
            if (visited.Add(seed)) queue.Enqueue(seed);
        }

        HashSet<string> assemblies = [with(StringComparer.OrdinalIgnoreCase)];
        while (queue.TryDequeue(out var current))
        {
            if (!reverseTypeGraph.TryGetValue(current, out var callers)) continue;
            foreach (var caller in callers)
            {
                if (visited.Add(caller))
                {
                    if (stopAssemblies is not null && stopAssemblies.Contains(caller.Assembly))
                        continue;
                    if (!string.Equals(caller.Assembly, libraryAssembly, StringComparison.OrdinalIgnoreCase))
                        assemblies.Add(caller.Assembly);
                    queue.Enqueue(caller);
                }
            }
        }
        return assemblies;
    }

    private static string? FindLibraryNodeId(DependencyGraph graph, string realLibraryProjectPath, string libraryAssemblyName, RealPathCache realPaths)
    {
        foreach (var node in graph.Nodes)
        {
            if (!string.Equals(node.Kind, "project", StringComparison.OrdinalIgnoreCase)) continue;
            if (node.ProjectPath is not null && SolutionFolder.PathComparer.Equals(realPaths.Get(node.ProjectPath), realLibraryProjectPath))
                return node.Id;
        }
        var byName = graph.Nodes.FirstOrDefault(n =>
            string.Equals(n.Kind, "project", StringComparison.OrdinalIgnoreCase)
            && string.Equals(n.Id, libraryAssemblyName, StringComparison.OrdinalIgnoreCase));
        return byName?.Id;
    }

    private static (Dictionary<string, List<string>> Unlisted, Dictionary<string, List<string>> EvaluatedOrProps) ScanRepoXmlPackageRefs(
        string directory,
        HashSet<string> evaluatedProjectPaths,
        RealPathCache realPaths)
    {
        Dictionary<string, List<string>> unlisted = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<string>> evaluatedOrProps = new(StringComparer.OrdinalIgnoreCase);
        Stack<string> pending = new([directory]);

        while (pending.TryPop(out var current))
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var file in files)
            {
                var isProject = SolutionFolder.IsProject(file);
                var fileName = Path.GetFileName(file);
                var isSharedMsBuild = string.Equals(fileName, "Directory.Build.props", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fileName, "Directory.Build.targets", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fileName, "Directory.Packages.props", StringComparison.OrdinalIgnoreCase);
                if (!isProject && !isSharedMsBuild) continue;

                var real = realPaths.Get(file);
                var targetMap = isProject && !evaluatedProjectPaths.Contains(real) ? unlisted : evaluatedOrProps;
                if (SolutionFolder.TryLoadXml(file) is { } doc)
                {
                    foreach (var el in doc.Descendants().Where(e => e.Name.LocalName is "PackageReference" or "GlobalPackageReference"))
                    {
                        var include = el.Attribute("Include")?.Value;
                        if (string.IsNullOrWhiteSpace(include)) continue;
                        foreach (var id in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            if (!targetMap.TryGetValue(id, out var list))
                            {
                                list = [];
                                targetMap[id] = list;
                            }
                            if (!list.Contains(real, SolutionFolder.PathComparer))
                                list.Add(real);
                        }
                    }
                }
            }

            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(current); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var child in dirs)
            {
                if (!SolutionFolder.SkippedDirectories.Contains(Path.GetFileName(child)) && (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                    pending.Push(child);
            }
        }
        return (unlisted, evaluatedOrProps);
    }

    private static HashSet<string> ReadNonBuiltSolutionProjects(string target, RealPathCache realPaths)
    {
        HashSet<string> result = [with(SolutionFolder.PathComparer)];
        if (!string.Equals(Path.GetExtension(target), ".slnx", StringComparison.OrdinalIgnoreCase)) return result;
        if (SolutionFolder.TryLoadXml(target) is not { } doc) return result;
        var dir = Path.GetDirectoryName(target)!;
        foreach (var proj in doc.Descendants("Project"))
        {
            var path = proj.Attribute("Path")?.Value;
            if (string.IsNullOrWhiteSpace(path)) continue;
            var buildEl = proj.Element("Build");
            if (buildEl is not null && string.Equals(buildEl.Attribute("Project")?.Value, "false", StringComparison.OrdinalIgnoreCase))
            {
                var full = Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar), dir);
                result.Add(realPaths.Get(full));
            }
        }
        return result;
    }

    private static bool IsOsSpecificTransitive(PackageAssetInfo assets)
    {
        if (assets.Id.StartsWith("System.Windows.", StringComparison.OrdinalIgnoreCase)
            || OsSpecificPackageExact.Contains(assets.Id))
            return true;
        if (assets.Id.StartsWith("System.DirectoryServices", StringComparison.OrdinalIgnoreCase)
            && assets.RuntimeTargetAssets.Any(path => path.StartsWith("runtimes/win", StringComparison.OrdinalIgnoreCase)))
            return true;
        if (assets.CompileAssets.IsEmpty && assets.RuntimeAssets.IsEmpty
            && !assets.RuntimeTargetAssets.IsEmpty
            && assets.RuntimeTargetAssets.All(path => path.StartsWith("runtimes/win", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private static int ParseDotNetMajor(string framework)
    {
        var match = NetMajorRegex().Match(framework);
        return match.Success && int.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var major) ? major : 0;
    }

    private static string? FindOlderAssetTfm(PackageAssetInfo assets, int projectMajor)
    {
        string? oldest = null;
        var oldestRank = int.MaxValue;
        foreach (var path in assets.CompileAssets.Concat(assets.RuntimeAssets))
        {
            var match = AssetTfmRegex().Match(path);
            if (!match.Success) continue;
            var tfm = match.Groups[1].Value;
            if (tfm.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase)) continue;
            var major = ParseDotNetMajor(tfm);
            if (major > 0 && projectMajor - major >= 3)
            {
                if (major < oldestRank) { oldestRank = major; oldest = tfm; }
            }
            else if (tfm.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase))
            {
                if (0 < oldestRank) { oldestRank = 0; oldest = tfm; }
            }
            else if (tfm.StartsWith("net4", StringComparison.OrdinalIgnoreCase))
            {
                if (-1 < oldestRank) { oldestRank = -1; oldest = tfm; }
            }
        }
        return oldest;
    }

    private static IReadOnlyList<string> FormatWhyPath(IReadOnlyCollection<DependencyNode> path, string root)
        => path.Select(node => node.Kind == "root"
            ? SolutionFolder.Shown(node.ProjectPath ?? "", root)
            : string.IsNullOrEmpty(node.Version) ? node.Id : $"{node.Id}/{node.Version}").ToArray();

    private static string? DynamicLoadingSummary(IEnumerable<AssemblyUsageInfo?> usages)
    {
        var dynamicLoad = usages
            .Where(usage => usage is not null)
            .SelectMany(usage => usage!.DynamicLoadingFindings)
            .ToArray();
        if (dynamicLoad.Length > 0)
            return $"assembly contains {dynamicLoad.Length} static dynamic-loading call(s) (e.g. {dynamicLoad[0].TargetType}.{dynamicLoad[0].TargetMember}); verify this package is not loaded dynamically at runtime";
        return null;
    }

    internal static string BuildRequiredHint(string targetPath, string? configuration)
    {
        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            var sibling = FindExistingSiblingConfiguration(targetPath, configuration);
            if (sibling is not null)
                return configuration is null
                    ? $" (or pass `-c {sibling}`, whose output already exists on disk)"
                    : $" (`dotnet build -c {configuration}`, or pass `-c {sibling}`, whose output already exists on disk)";
        }
        return configuration is null ? " (`dotnet build`)" : $" (`dotnet build -c {configuration}`)";
    }

    private static string? FindExistingSiblingConfiguration(string targetPath, string? configuration)
    {
        var end = targetPath.LastIndexOfAny(['/', '\\']);
        while (end > 0)
        {
            var start = targetPath.LastIndexOfAny(['/', '\\'], end - 1) + 1;
            var segment = targetPath.AsSpan(start, end - start);
            var isDebug = MatchesConfigSegment(segment, "debug");
            var isRelease = !isDebug && MatchesConfigSegment(segment, "release");
            if (isDebug || isRelease)
            {
                var (fromLength, toLower, label) = isDebug
                    ? (5, "release", "Release")
                    : (7, "debug", "Debug");
                var allowed = configuration is null
                    || (isDebug && string.Equals(configuration, "Debug", StringComparison.OrdinalIgnoreCase))
                    || (isRelease && string.Equals(configuration, "Release", StringComparison.OrdinalIgnoreCase));
                if (!allowed) return null;
                var replacement = char.IsUpper(segment[0])
                    ? string.Concat(char.ToUpperInvariant(toLower[0]).ToString(), toLower[1..])
                    : toLower;
                var candidate = string.Concat(targetPath.AsSpan(0, start), replacement, targetPath.AsSpan(start + fromLength));
                return File.Exists(candidate) ? label : null;
            }
            end = start - 1;
        }
        return null;
    }

    private static bool MatchesConfigSegment(ReadOnlySpan<char> segment, string nameLower)
        => segment.Length >= nameLower.Length
            && segment[..nameLower.Length].Equals(nameLower, StringComparison.OrdinalIgnoreCase)
            && (segment.Length == nameLower.Length || segment[nameLower.Length] == '_');

    // Only matches umbrella -> sub-package (e.g. ModelContextProtocol -> ModelContextProtocol.Core),
    // never satellite -> root (e.g. an unused Serilog.Sinks.Console depending on used Serilog).
    private static bool IsSamePackageFamily(string parentId, string childId)
        => childId.StartsWith(parentId + ".", StringComparison.OrdinalIgnoreCase);

    private static bool IsSharedBclPackage(string id)
        => id.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("Microsoft.Bcl.", StringComparison.OrdinalIgnoreCase)
            || string.Equals(id, "NETStandard.Library", StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> ParseAssetTokens(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? []
            : raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool IsPrivateAll(string? privateAssets)
        => ParseAssetTokens(privateAssets).Contains("all");

    private static bool BlocksCompileAndRuntimeFlow(string? privateAssets)
    {
        var tokens = ParseAssetTokens(privateAssets);
        return tokens.Contains("all") || (tokens.Contains("compile") && tokens.Contains("runtime"));
    }

    private static bool ExcludesAsset(HashSet<string> excluded, HashSet<string> included, string assetKind)
    {
        if (excluded.Contains("all") || excluded.Contains(assetKind)) return true;
        if (included.Count > 0 && !included.Contains("all") && !included.Contains(assetKind)) return true;
        return false;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    public static int CategoryOrder(string category) => category switch
    {
        UnusedPackage => 0,
        UnusedCpmVersion => 1,
        OverScopedPackage => 2,
        FanOutBloat => 3,
        SdkProfileBloat => 4,
        TransitiveBloat => 5,
        _ => 99
    };

    [GeneratedRegex(@"^net(\d+)\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NetMajorRegex();

    [GeneratedRegex(@"^(?:lib|ref)/([^/]+)/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AssetTfmRegex();

    private enum RefOrigin { Project, SharedProps, Sdk }

    private sealed record EvaluatedPackageReference(
        string Id,
        string VersionOverride,
        string PrivateAssets,
        string IncludeAssets,
        string ExcludeAssets,
        string GeneratePathProperty,
        string IsImplicitlyDefined,
        string Sdk,
        string DefiningFile);

    private sealed record EvaluatedGlobalPackageReference(string Id, string DefiningFile);

    private sealed record EvaluatedPackageVersion(string Id, string Version, string DefiningFile);

    private sealed record EvaluatedProjectReference(string FullPath, string ReferenceOutputAssembly, string OutputItemType);

    private sealed record UnreadSource(string File, string Path, string Reason);

    private sealed record CompiledSources(IReadOnlyList<ConditionalAttributeScanner.SourceFile> Files, IReadOnlyList<UnreadSource> Unread);

    private sealed record ProjectEvaluation(
        string ProjectPath,
        string AssetsPath,
        string TargetPath,
        string Framework,
        IReadOnlyList<string> MultiTargetFrameworks,
        string RuntimeIdentifier,
        bool ManagePackageVersionsCentrally,
        bool CentralPackageTransitivePinningEnabled,
        string? DirectoryPackagesPropsPath,
        bool ExplicitlyPackable,
        string IncludeBuildOutput,
        bool PackAsTool,
        bool UsingMsTestSdk,
        string TestingExtensionsProfile,
        string OutputType,
        IReadOnlyList<EvaluatedPackageReference> PackageReferences,
        IReadOnlyList<EvaluatedGlobalPackageReference> GlobalPackageReferences,
        IReadOnlyList<EvaluatedPackageVersion> PackageVersions,
        IReadOnlyList<EvaluatedProjectReference> ProjectReferences,
        IReadOnlyList<string> CompileFiles,
        HashSet<string> GlobalUsings,
        Dictionary<string, string> GlobalUsingAliases);

    private sealed record ProjectSnapshot(
        ProjectEvaluation Eval,
        string RealProjectPath,
        string ShownProject,
        TargetAssetsSnapshot Assets,
        GraphIndex GraphIndex,
        AssemblyUsageInfo? AssemblyUsage,
        LayersReport? Layers);

    private sealed record EvaluatedPackageRef(
        ProjectSnapshot Snapshot,
        EvaluatedPackageReference PackageRef,
        PackageAssetInfo PackageAssets,
        RefOrigin Origin,
        string RealDefiningFile,
        string ShownDefiningFile,
        int DefiningLine,
        bool IsGlobalRef,
        PackageUsageOutcome Outcome);

    private sealed class GraphIndex(
        string rootId,
        Dictionary<string, DependencyNode> nodesById,
        Dictionary<string, List<DependencyEdge>> outgoing)
    {
        public string RootId { get; } = rootId;
        public Dictionary<string, DependencyNode> NodesById { get; } = nodesById;
        public Dictionary<string, List<DependencyEdge>> Outgoing { get; } = outgoing;

        public static GraphIndex Build(DependencyGraph graph)
        {
            Dictionary<string, DependencyNode> nodesById = new(graph.Nodes.Length, StringComparer.OrdinalIgnoreCase);
            foreach (var node in graph.Nodes) nodesById[node.Id] = node;
            Dictionary<string, List<DependencyEdge>> outgoing = new(StringComparer.OrdinalIgnoreCase);
            foreach (var edge in graph.Edges)
            {
                if (!outgoing.TryGetValue(edge.From, out var list)) outgoing[edge.From] = list = [];
                list.Add(edge);
            }
            return new(graph.RootId, nodesById, outgoing);
        }
    }

    private sealed class RealPathCache
    {
        private readonly Dictionary<string, string> _cache = new(SolutionFolder.PathComparer);

        public string Get(string path)
        {
            if (_cache.TryGetValue(path, out var resolved)) return resolved;
            resolved = PathSpelling.RealPath(path);
            _cache[path] = resolved;
            return resolved;
        }

        public bool Same(string first, string second)
            => SolutionFolder.PathComparer.Equals(Get(first), Get(second));
    }

    private sealed class BloatAccumulator(string reason, IReadOnlyList<string>? whyPath, string sampleFramework)
    {
        public string Reason { get; } = reason;
        public IReadOnlyList<string>? WhyPath { get; } = whyPath;
        public string SampleFramework { get; } = sampleFramework;
        public string? MtpTelemetryVersion { get; set; }
        public SortedSet<string> Projects { get; } = new(StringComparer.Ordinal);
    }

    private sealed class PathAndPackageComparer : IEqualityComparer<(string Path, string Package)>
    {
        public static PathAndPackageComparer Instance { get; } = new();

        public bool Equals((string Path, string Package) x, (string Path, string Package) y)
            => SolutionFolder.PathComparer.Equals(x.Path, y.Path)
                && string.Equals(x.Package, y.Package, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Path, string Package) obj)
            => HashCode.Combine(SolutionFolder.PathComparer.GetHashCode(obj.Path),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Package));
    }

    private sealed class AssemblyTypeComparer : IEqualityComparer<(string Assembly, string Type)>
    {
        public static AssemblyTypeComparer Instance { get; } = new();

        public bool Equals((string Assembly, string Type) x, (string Assembly, string Type) y)
            => string.Equals(x.Assembly, y.Assembly, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Type, y.Type, StringComparison.Ordinal);

        public int GetHashCode((string Assembly, string Type) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Assembly),
                StringComparer.Ordinal.GetHashCode(obj.Type));
    }

    private sealed class XmlLocationCache
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, XDocument?> _docs = new(SolutionFolder.PathComparer);

        public bool HasExplicitPackableDeclaration(string projectPath, string repoRoot)
        {
            var (file, _) = FindPropertyLocation(projectPath, repoRoot, "IsPackable", "true");
            if (file is not null) return true;
            var (genFile, _) = FindPropertyLocation(projectPath, repoRoot, "GeneratePackageOnBuild", "true");
            return genFile is not null;
        }

        public int FindPackageReferenceLine(string file, string packageId, bool isGlobal)
        {
            var doc = Load(file);
            if (doc is null) return 0;
            var elementName = isGlobal ? "GlobalPackageReference" : "PackageReference";
            return FindItemLine(doc, elementName, packageId);
        }

        public int FindPackageVersionLine(string file, string packageId)
        {
            var doc = Load(file);
            return doc is null ? 0 : FindItemLine(doc, "PackageVersion", packageId);
        }

        public (string? File, int Line) FindPropertyLocation(string projectPath, string repoRoot, string propertyName, string expectedValue)
        {
            List<string> candidates = [projectPath];
            for (var dir = Path.GetDirectoryName(projectPath); dir is not null && SolutionFolder.IsWithin(dir, repoRoot); dir = Path.GetDirectoryName(dir))
            {
                candidates.Add(Path.Combine(dir, "Directory.Build.props"));
                candidates.Add(Path.Combine(dir, "Directory.Build.targets"));
            }

            foreach (var file in candidates)
            {
                var doc = Load(file);
                if (doc is null) continue;
                foreach (var el in doc.Descendants().Where(e => string.Equals(e.Name.LocalName, propertyName, StringComparison.OrdinalIgnoreCase)))
                {
                    if (string.Equals(el.Value.Trim(), expectedValue, StringComparison.OrdinalIgnoreCase))
                        return (file, ((IXmlLineInfo)el).LineNumber);
                }
            }
            return (null, 0);
        }

        private static int FindItemLine(XDocument doc, string elementName, string packageId)
        {
            foreach (var el in doc.Descendants().Where(e => string.Equals(e.Name.LocalName, elementName, StringComparison.OrdinalIgnoreCase)))
            {
                var raw = el.Attribute("Include")?.Value ?? el.Attribute("Update")?.Value;
                if (string.IsNullOrWhiteSpace(raw)) continue;
                foreach (var item in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (string.Equals(item, packageId, StringComparison.OrdinalIgnoreCase))
                        return ((IXmlLineInfo)el).LineNumber;
                }
            }
            return 0;
        }

        private XDocument? Load(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            return _docs.GetOrAdd(path, static file =>
                File.Exists(file) ? SolutionFolder.TryLoadXml(file, LoadOptions.SetLineInfo) : null);
        }
    }
}
