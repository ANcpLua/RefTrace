using System.Text.Json;
using System.Text.RegularExpressions;
using RefTrace.Core;

namespace RefTrace.Build;

public sealed record OutdatedOptions(string Target, bool Prerelease = false);

// Kind is package, tool, msbuild-sdk or sdk. Places are the projects that resolve the version, or the files
// that pin it, relative to the solution folder.
public sealed record OutdatedVersion(string Kind, string Id, string Current, string Latest, string Step, IReadOnlyList<string> Places);

// A tool manifest with tools that dotnet never reads, because the manifest it reads first sets isRoot.
public sealed record UnreadManifest(string Path, string ReadInstead);

// One jb on this machine next to Rider. Scope is tool-manifest or global; Relation is same, older or newer
// than Rider. Update holds the arguments of the dotnet command that brings this jb to Rider's version, to run
// in Root; it is null when jb is not older or no package source lists that version.
public sealed record JbTool(string Scope, string Version, string? Manifest, string Relation, IReadOnlyList<string>? Update);

// Version and App are null when no Rider installation was found; then Jb is empty.
public sealed record RiderComparison(string? Version, string? App, IReadOnlyList<JbTool> Jb);

// Verdict is incomplete when a check could not run (Problems says which), else fail when something is
// outdated, a tool manifest is never read or a jb is older than Rider, else pass.
public sealed record OutdatedReport(string Solution, string Root, string Verdict, bool Prerelease,
    IReadOnlyList<OutdatedVersion> Outdated, IReadOnlyList<UnreadManifest> UnreadManifests, RiderComparison Rider,
    IReadOnlyList<string> Notes, IReadOnlyList<string> Problems);

// The version checks of a solution: the packages its projects resolve, and the versions pinned outside the
// projects, which `dotnet list package` leaves out: local tools, MSBuild SDKs and the .NET SDK.
public static partial class OutdatedInspector
{
    // Where dotnet looks for a local tool manifest in each folder, in its order; it stops at one with isRoot.
    private static readonly string[] ToolManifests = [Path.Combine(".config", "dotnet-tools.json"), "dotnet-tools.json"];

    // dotnet list package reports this for every project that is not a NuGet project, such as an .esproj.
    private const string NotAPackageReferenceProject = "is not a PackageReference project";

    // NuGet's sentence for a source it cannot reach (NU1301).
    private const string SourceUnreachable = "Unable to load the service index for source";

    private sealed record Pin(string Kind, string Id, string Version, string Source);
    private sealed record Row(string Kind, string Id, string Current, string Latest, string Place);
    private sealed record Search(IReadOnlyList<string> Versions, string Problem);

    public static async Task<OutdatedReport> RunAsync(OutdatedOptions options, MachineHost host,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = WarningsInspector.ResolveTarget(options.Target, host.CurrentDirectory);
        var root = Path.GetDirectoryName(target)!;
        var environment = SolutionFolder.Environment(root);
        Task<ProcessResult> Start(IReadOnlyList<string> arguments, TimeSpan timeout)
            => host.Run(new("dotnet", arguments, root, timeout, environment), cancellationToken);

        var sdk = await Start(["--version"], TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        if (sdk.ExitCode != 0 || string.IsNullOrWhiteSpace(sdk.Output))
            throw new InspectionException("sdk-unavailable", "dotnet could not select an SDK for this folder: " + SolutionFolder.FirstLines(sdk), root);

        List<string> problems = [];
        List<string> notes = [];
        // `dotnet list package` restores in place, as Rider does when it opens the solution.
        List<string> list = ["list", target, "package", "--outdated", "--format", "json"];
        if (options.Prerelease) list.Add("--include-prerelease");
        var listing = Start(list, TimeSpan.FromMinutes(30));
        var localListing = Start(SolutionFolder.LocalToolsCommand, TimeSpan.FromMinutes(1));
        var globalListing = Start(["tool", "list", "--global", "--format", "json"], TimeSpan.FromMinutes(1));
        var riderApp = host.RiderApps.FirstOrDefault(app => InspectCodeNotes.RiderVersion([app]).Length != 0);
        var riderVersion = riderApp is null ? "" : InspectCodeNotes.RiderVersion([riderApp]);

        List<Pin> pins = [];
        List<UnreadManifest> unread = [];
        string? pinnedSdk = null, sdkSource = null;
        try
        {
            if (SolutionFolder.GlobalJsonPath(root) is { } globalJson)
            {
                using var document = SolutionFolder.ReadJson(globalJson);
                var shown = SolutionFolder.Shown(globalJson, root);
                if (SolutionFolder.Child(document.RootElement, "msbuild-sdks") is { ValueKind: JsonValueKind.Object } sdks)
                    pins.AddRange(sdks.EnumerateObject().Where(item => item.Value.ValueKind == JsonValueKind.String)
                        .Select(item => new Pin("msbuild-sdk", item.Name, item.Value.GetString()!, shown + " msbuild-sdks")));
                (pinnedSdk, sdkSource) = (SolutionFolder.Text(SolutionFolder.Child(document.RootElement, "sdk") ?? default, "version"), shown + " sdk");
            }
            var (manifests, unreadTools) = UnreadManifests(root);
            unread.AddRange(manifests);
            pins.AddRange(unreadTools);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            problems.Add("global.json or a tool manifest could not be read: " + error.Message);
        }

        var local = SolutionFolder.LocalTools(await localListing.ConfigureAwait(false));
        if (local is null) problems.Add("the local tool check could not run: " + SolutionFolder.FirstLines(await localListing.ConfigureAwait(false)));
        pins.AddRange((local ?? []).Select(tool => new Pin("tool", tool.PackageId, tool.Version, SolutionFolder.Shown(tool.Manifest, root))));
        var globalJb = SolutionFolder.GlobalTools(await globalListing.ConfigureAwait(false))
            .FirstOrDefault(tool => IsJb(tool.PackageId)).Version;
        var localJb = (local ?? []).FirstOrDefault(tool => IsJb(tool.PackageId));

        // One search per package and kind of version: a prerelease pin is compared with prereleases too.
        var compareWithRider = riderVersion.Length != 0 && (localJb is not null || globalJb is not null);
        var riderKey = (Id: InspectCodeNotes.ToolPackage.ToLowerInvariant(), options.Prerelease);
        var keys = pins.Select(pin => (Id: pin.Id.ToLowerInvariant(), Prerelease: options.Prerelease || ReleaseCatalog.IsPrerelease(pin.Version)))
            .Concat(compareWithRider ? [riderKey] : []).Distinct().ToArray();
        using var slots = new SemaphoreSlim(8);
        Dictionary<(string Id, bool Prerelease), Task<Search>> searching = [];
        foreach (var key in keys) searching[key] = SearchAsync(key.Id, key.Prerelease, Start, slots, cancellationToken);
        var sdkChecking = pinnedSdk is null ? null : SdkRowsAsync(pinnedSdk, sdkSource!, options.Prerelease, host, cancellationToken);
        await Task.WhenAll(searching.Values.Cast<Task>().Append(listing)).ConfigureAwait(false);

        List<Row> rows = [];
        Dictionary<string, List<string>> failedSearches = new(StringComparer.Ordinal);
        HashSet<(string Id, bool Prerelease)> reportedProblems = [];
        foreach (var pin in pins.OrderBy(pin => pin.Source, StringComparer.Ordinal).ThenBy(pin => pin.Id, StringComparer.OrdinalIgnoreCase))
        {
            var prerelease = options.Prerelease || ReleaseCatalog.IsPrerelease(pin.Version);
            var searchKey = (pin.Id.ToLowerInvariant(), prerelease);
            var found = await searching[searchKey].ConfigureAwait(false);
            if (!ReleaseCatalog.IsVersion(pin.Version))
                problems.Add($"{pin.Id} {pin.Version} ({pin.Source}) is not a NuGet version, so it was not compared");
            else
            {
                if (found.Problem.Length != 0)
                {
                    reportedProblems.Add(searchKey);
                    if (failedSearches.TryGetValue(found.Problem, out var names)) names.Add(pin.Id);
                    else failedSearches[found.Problem] = [pin.Id];
                }
                if (ReleaseCatalog.Newest(found.Versions, pin.Version, prerelease) is not { } latest)
                {
                    if (found.Problem.Length == 0) problems.Add($"{pin.Id} ({pin.Source}) is on no package source");
                }
                else if (ReleaseCatalog.Compare(latest, pin.Version) > 0)
                    rows.Add(new(pin.Kind, pin.Id, pin.Version, latest, pin.Source));
            }
        }
        problems.AddRange(failedSearches.Select(failed =>
            $"{string.Join(", ", failed.Value.Distinct(StringComparer.OrdinalIgnoreCase))} could not be looked up: {failed.Key}"));
        var unreachable = false;
        if (sdkChecking is not null)
        {
            try { rows.AddRange(await sdkChecking.ConfigureAwait(false)); }
            catch (InspectionException error)
            {
                unreachable = error.Code is "feed-unavailable" or "timeout";
                problems.Add($"the .NET SDK check could not run: {error.Message}");
            }
        }
        rows = [.. rows.OrderBy(row => row.Place, StringComparer.Ordinal).ThenBy(row => row.Id, StringComparer.OrdinalIgnoreCase)];

        // The pins come first: a few versions that hold for the whole repository.
        var packages = await PackagesAsync(await listing.ConfigureAwait(false), root, options.Prerelease, Start, slots, searching, reportedProblems, problems, cancellationToken).ConfigureAwait(false);
        var mstest = pins.FirstOrDefault(pin => string.Equals(pin.Id, "MSTest.Sdk", StringComparison.OrdinalIgnoreCase));
        if (mstest is not null)
        {
            // MSTest.Sdk adds these packages and sets their versions (MSTestVersion, MicrosoftTestingPlatformVersion, ...).
            var folded = packages.Where(row => AddedByTestSdk().IsMatch(row.Id) && !string.Equals(row.Id, "MSTest.Sdk", StringComparison.OrdinalIgnoreCase))
                .Select(row => row.Id).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            if (folded.Length != 0)
            {
                packages = [.. packages.Where(row => !folded.Contains(row.Id, StringComparer.Ordinal))];
                var names = string.Join(", ", folded.Take(4)) + (folded.Length > 4 ? $" and {folded.Length - 4} more" : "");
                var raise = rows.Any(row => row.Kind == "msbuild-sdk" && string.Equals(row.Id, mstest.Id, StringComparison.OrdinalIgnoreCase));
                notes.Add($"{folded.Length} package{(folded.Length == 1 ? "" : "s")} that MSTest.Sdk adds {(folded.Length == 1 ? "has a newer version" : "have newer versions")} ({names}). "
                    + (raise ? $"MSTest.Sdk {mstest.Version} sets their versions, so raise MSTest.Sdk ({mstest.Source}), not each package."
                        : $"MSTest.Sdk {mstest.Version} ({mstest.Source}) sets their versions and has no newer release, so there is nothing to raise."));
            }
        }
        rows.AddRange(packages);

        var rider = new RiderComparison(riderVersion.Length == 0 ? null : riderVersion, riderApp, []);
        if (compareWithRider)
        {
            var listed = await searching[riderKey].ConfigureAwait(false);
            // The package version that is Rider's version, as the source spells it.
            var match = listed.Versions.FirstOrDefault(version => ReleaseCatalog.Compare(version, riderVersion) == 0);
            List<JbTool> tools = [];
            if (localJb is not null) tools.Add(Jb("tool-manifest", localJb.Version, SolutionFolder.Shown(localJb.Manifest, root)));
            if (globalJb is not null) tools.Add(Jb("global", globalJb, null));
            rider = rider with { Jb = tools };
            if (match is null && tools.Any(tool => tool.Relation == "older"))
            {
                if (listed.Versions.Count == 0 || listed.Problem.Length != 0)
                    problems.Add($"{InspectCodeNotes.ToolPackage} could not be looked up for the comparison with Rider"
                        + (listed.Problem.Length == 0 ? "" : ": " + listed.Problem));
                else
                    notes.Add($"No package source lists {InspectCodeNotes.ToolPackage} {riderVersion} yet, so there is no jb to raise to Rider's version.");
            }

            JbTool Jb(string scope, string version, string? manifest)
            {
                var order = ReleaseCatalog.Compare(version, riderVersion);
                IReadOnlyList<string>? update = order >= 0 || match is null ? null
                    : manifest is null ? ["dotnet", "tool", "update", "--global", InspectCodeNotes.ToolPackage, "--version", match]
                    : ["dotnet", "tool", "update", InspectCodeNotes.ToolPackage, "--version", match, "--tool-manifest", manifest];
                return new(scope, version, manifest, order == 0 ? "same" : order < 0 ? "older" : "newer", update);
            }
        }

        if (unreachable || problems.Any(problem => problem.Contains(SourceUnreachable, StringComparison.Ordinal)))
            notes.Add("A package source or the .NET release index did not answer. `ref outdated` asks them for newer versions, so it needs "
                + "the network: run it again when the network is back.");

        // A version outdated in several projects is one row, and one pinned in several files names the files.
        var outdated = rows.GroupBy(row => (row.Kind, row.Id, row.Current, row.Latest))
            .Select(group => new OutdatedVersion(group.Key.Kind, group.Key.Id, group.Key.Current, group.Key.Latest,
                group.Key.Kind == "sdk" ? SdkStep(group.Key.Current, group.Key.Latest) : ReleaseCatalog.Step(group.Key.Current, group.Key.Latest),
                group.Select(row => row.Place).Distinct(StringComparer.Ordinal).ToArray())).ToArray();
        var verdict = problems.Count != 0 ? "incomplete"
            : outdated.Length != 0 || unread.Count != 0 || rider.Jb.Any(tool => tool.Update is not null) ? "fail" : "pass";
        return new(target, root, verdict, options.Prerelease, outdated, unread, rider, notes, problems);
    }

    // The outdated top-level packages in the answer of `dotnet list package --outdated --format json`, one row per
    // package and project. Packages the SDK adds itself are left out: it updates them.
    private static (string Id, string Resolved, string Latest, string Project)[] ParsePackages(string json, string root)
    {
        using var document = JsonDocument.Parse(json);
        SortedSet<(string Project, string Id, string Resolved, string Latest)> found = new(Comparer<(string Project, string Id, string Resolved, string Latest)>.Create((a, b) =>
        {
            var order = string.CompareOrdinal(a.Project, b.Project);
            if (order == 0) order = StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id);
            if (order == 0) order = string.CompareOrdinal(a.Id, b.Id);
            if (order == 0) order = string.CompareOrdinal(a.Resolved, b.Resolved);
            return order == 0 ? string.CompareOrdinal(a.Latest, b.Latest) : order;
        }));
        foreach (var project in SolutionFolder.Items(SolutionFolder.Child(document.RootElement, "projects")))
        {
            var path = DiagnosticSources.Relative(SolutionFolder.Text(project, "path") ?? "", root);
            foreach (var framework in SolutionFolder.Items(SolutionFolder.Child(project, "frameworks")))
                foreach (var package in SolutionFolder.Items(SolutionFolder.Child(framework, "topLevelPackages")))
                    if (SolutionFolder.Child(package, "autoReferenced") is not { ValueKind: JsonValueKind.True } && SolutionFolder.Text(package, "id") is { } id)
                        found.Add((path, id, SolutionFolder.Text(package, "resolvedVersion") ?? "?", SolutionFolder.Text(package, "latestVersion") ?? "?"));
        }
        return found.Select(item => (item.Id, item.Resolved, item.Latest, item.Project)).ToArray();
    }

    // Error-level problems in that answer, other than projects NuGet does not manage. A restore that fails
    // inside the command still prints valid JSON, with no projects: without this it would read as "nothing outdated".
    private static string[] PackageErrors(string json)
    {
        using var document = JsonDocument.Parse(json);
        return SolutionFolder.Items(SolutionFolder.Child(document.RootElement, "problems"))
            .Where(problem => SolutionFolder.Text(problem, "level") == "error")
            .Select(problem => string.Join(' ', (SolutionFolder.Text(problem, "text") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .Where(text => !text.Contains(NotAPackageReferenceProject, StringComparison.Ordinal)).ToArray();
    }

    // Tool manifests with tools that dotnet never reads, because one before them sets isRoot, and their tools:
    // whoever moves them into the manifest that is read needs to know their newest versions too.
    private static (List<UnreadManifest> Manifests, List<Pin> Tools) UnreadManifests(string root)
    {
        List<UnreadManifest> manifests = [];
        List<Pin> pins = [];
        string? stop = null;
        foreach (var folder in RepositoryFolders(root))
            foreach (var name in ToolManifests)
            {
                var path = Path.Combine(folder, name);
                if (!File.Exists(path)) continue;
                using var manifest = SolutionFolder.ReadJson(path);
                var tools = SolutionFolder.Child(manifest.RootElement, "tools") is { ValueKind: JsonValueKind.Object } listed ? listed.EnumerateObject().ToArray() : [];
                if (stop is not null && tools.Length != 0)
                {
                    var shown = SolutionFolder.Shown(path, root);
                    manifests.Add(new(shown, SolutionFolder.Shown(stop, root)));
                    pins.AddRange(tools.Where(tool => SolutionFolder.Text(tool.Value, "version") is not null)
                        .Select(tool => new Pin("tool", tool.Name, SolutionFolder.Text(tool.Value, "version")!, shown + " (not read)")));
                }
                else if (stop is null && SolutionFolder.Child(manifest.RootElement, "isRoot") is { ValueKind: JsonValueKind.True }) stop = path;
            }
        return (manifests, pins);
    }

    // root and its parents up to the Git root; outside Git, up to the file system's root.
    private static List<string> RepositoryFolders(string root)
    {
        List<string> folders = [];
        for (var folder = root; folder is not null; folder = Path.GetDirectoryName(folder))
        {
            folders.Add(folder);
            if (Path.Exists(Path.Combine(folder, ".git"))) break;
        }
        return folders;
    }

    private static async Task<List<Row>> PackagesAsync(ProcessResult listing, string root, bool includePrerelease,
        Func<IReadOnlyList<string>, TimeSpan, Task<ProcessResult>> start, SemaphoreSlim slots,
        Dictionary<(string Id, bool Prerelease), Task<Search>> searching, HashSet<(string Id, bool Prerelease)> reportedProblems,
        List<string> problems, CancellationToken token)
    {
        (string Id, string Resolved, string Latest, string Project)[] parsed;
        try
        {
            var errors = PackageErrors(listing.Output);
            if (errors.Length != 0)
                problems.Add($"the package check could not run: {errors[0]}" + (errors.Length > 1 ? $" (and {errors.Length - 1} more)" : ""));
            parsed = ParsePackages(listing.Output, root);
        }
        catch (JsonException)
        {
            problems.Add("the package check could not run: " + SolutionFolder.FirstLines(listing));
            return [];
        }

        List<Row> rows = [];
        List<(string Id, string Resolved, string Latest, string Project)> prereleaseFallback = [];
        List<(string Id, string Resolved, string Latest, string Project)> unresolved = [];
        foreach (var item in parsed)
        {
            if (ReleaseCatalog.IsVersion(item.Latest))
                rows.Add(new("package", item.Id, item.Resolved, item.Latest, item.Project));
            else if (!includePrerelease && ReleaseCatalog.IsPrerelease(item.Resolved))
                prereleaseFallback.Add(item);
            else
                unresolved.Add(item);
        }

        if (prereleaseFallback.Count != 0)
        {
            Dictionary<string, Task<Search>> lookups = new(StringComparer.Ordinal);
            foreach (var lowerId in prereleaseFallback.Select(item => item.Id.ToLowerInvariant()).Distinct(StringComparer.Ordinal))
            {
                var key = (lowerId, true);
                if (!searching.TryGetValue(key, out var task))
                    searching[key] = task = SearchAsync(lowerId, true, start, slots, token);
                lookups[lowerId] = task;
            }
            await Task.WhenAll(lookups.Values).ConfigureAwait(false);

            Dictionary<string, List<string>> failedLookups = new(StringComparer.Ordinal);
            foreach (var item in prereleaseFallback)
            {
                var lowerId = item.Id.ToLowerInvariant();
                var found = await lookups[lowerId].ConfigureAwait(false);
                if (found.Problem.Length != 0 && !reportedProblems.Contains((lowerId, true)))
                {
                    if (failedLookups.TryGetValue(found.Problem, out var names)) names.Add(item.Id);
                    else failedLookups[found.Problem] = [item.Id];
                }
                if (ReleaseCatalog.Newest(found.Versions, item.Resolved, prerelease: true) is { } newest)
                {
                    if (ReleaseCatalog.Compare(newest, item.Resolved) > 0)
                        rows.Add(new("package", item.Id, item.Resolved, newest, item.Project));
                }
                else if (found.Problem.Length == 0)
                {
                    unresolved.Add(item);
                }
            }
            problems.AddRange(failedLookups.Select(failed =>
                $"{string.Join(", ", failed.Value.Distinct(StringComparer.OrdinalIgnoreCase))} could not be looked up: {failed.Key}"));
        }

        foreach (var group in unresolved
            .GroupBy(item => (Id: item.Id.ToLowerInvariant(), item.Resolved, item.Latest))
            .OrderBy(group => group.Key.Id, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Resolved, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Latest, StringComparer.Ordinal))
        {
            var places = FormatPlaces(group.Select(item => item.Project).Distinct(StringComparer.Ordinal).ToArray());
            problems.Add($"{group.First().Id} {group.Key.Resolved} ({places}) was not compared: the package sources answered \"{group.Key.Latest}\"");
        }
        return rows;
    }

    private static string FormatPlaces(IReadOnlyList<string> places)
    {
        if (places.Count == 1) return places[0];
        return places.All(place => place.EndsWith("proj", StringComparison.OrdinalIgnoreCase))
            ? $"{places.Count} projects: {string.Join(", ", places.Select(Path.GetFileNameWithoutExtension))}"
            : $"{places.Count} places: {string.Join(", ", places)}";
    }

    // Every version of one package on the sources NuGet uses in the folder, and any problem the search reported.
    private static async Task<Search> SearchAsync(string package, bool prerelease,
        Func<IReadOnlyList<string>, TimeSpan, Task<ProcessResult>> start, SemaphoreSlim slots, CancellationToken token)
    {
        await slots.WaitAsync(token).ConfigureAwait(false);
        ProcessResult result;
        try
        {
            List<string> arguments = ["package", "search", package, "--exact-match", "--format", "json"];
            if (prerelease) arguments.Add("--prerelease");
            result = await start(arguments, TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        }
        finally { slots.Release(); }
        return ParseSearch(result.Output, package) ?? new([], SolutionFolder.FirstLines(result));
    }

    // The answer of `dotnet package search --exact-match --format json`; null when it is none.
    private static Search? ParseSearch(string json, string package)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            List<string> versions = [];
            var problems = SolutionFolder.Items(SolutionFolder.Child(document.RootElement, "problems")).Select(ProblemText).ToList();
            foreach (var source in SolutionFolder.Items(SolutionFolder.Child(document.RootElement, "searchResult")))
            {
                problems.AddRange(SolutionFolder.Items(SolutionFolder.Child(source, "problems")).Select(ProblemText));
                versions.AddRange(SolutionFolder.Items(SolutionFolder.Child(source, "packages"))
                    .Where(found => string.Equals(SolutionFolder.Text(found, "id"), package, StringComparison.OrdinalIgnoreCase))
                    .Select(found => SolutionFolder.Text(found, "version")).OfType<string>());
            }
            return new(versions, string.Join("; ", problems.Where(problem => problem.Length != 0).Distinct(StringComparer.Ordinal)));
        }
        catch (JsonException) { return null; }

        static string ProblemText(JsonElement problem)
            => problem.ValueKind == JsonValueKind.String ? problem.GetString() ?? "" : SolutionFolder.Text(problem, "text") ?? problem.ToString();
    }

    // The newest SDK of the pin's own channel, and the newest one of a later channel.
    private static async Task<IReadOnlyList<Row>> SdkRowsAsync(string pinned, string source, bool prerelease, MachineHost host, CancellationToken token)
    {
        if (!ReleaseCatalog.IsVersion(pinned))
            throw new InspectionException("invalid-artifact", $"{pinned} ({source}) is not a version.");
        var channels = DotNetReleases.Parse(await host.SdkReleaseIndex(token).ConfigureAwait(false));
        return SdkRows(pinned, source, prerelease, channels);
    }

    private static List<Row> SdkRows(string pinned, string source, bool prerelease, IReadOnlyList<SdkChannel> channels)
    {
        List<Row> rows = [];
        var parts = pinned.Split('-', '+')[0].Split('.');
        var channel = parts.Length >= 2 ? parts[0] + "." + parts[1] : "";
        var inChannel = ReleaseCatalog.Newest(channels.Where(item => item.Channel == channel).Select(item => item.LatestSdk), pinned, prerelease);
        if (inChannel is not null && ReleaseCatalog.Compare(inChannel, pinned) > 0) rows.Add(new("sdk", ".NET SDK", pinned, inChannel, source));
        var overall = ReleaseCatalog.Newest(channels.Select(item => item.LatestSdk), pinned, prerelease);
        if (overall is not null && ReleaseCatalog.Compare(overall, pinned) > 0 && overall != inChannel) rows.Add(new("sdk", ".NET SDK", pinned, overall, source));
        return rows;
    }

    // An SDK version is major.minor.band-and-patch: 11.0.205 is patch 05 of feature band 2 of .NET 11.0.
    private static string SdkStep(string current, string latest)
    {
        var step = ReleaseCatalog.Step(current, latest);
        if (step != "patch") return step;
        static int Band(string version)
        {
            var parts = version.Split('-', '+')[0].Split('.');
            return parts.Length > 2 && int.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var patch)
                ? patch / 100 : 0;
        }
        return Band(current) == Band(latest) ? "patch" : "feature band";
    }

    private static bool IsJb(string packageId) => string.Equals(packageId, InspectCodeNotes.ToolPackage, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^(MSTest\.|Microsoft\.Testing\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AddedByTestSdk();
}
