using System.Text.RegularExpressions;
using RefTrace.BuildLogger;
using RefTrace.Core;

namespace RefTrace.Build;

// RiderOnly runs Rider's inspections without the rebuild. It is for a caller whose own build treats warnings as
// errors and has just succeeded here: after such a build the rebuild can only repeat its result.
public sealed record WarningsOptions(string Target, IReadOnlyList<string> Files, bool Gate = false,
    bool Suggestions = false, string? Configuration = null, bool RiderOnly = false);

public sealed record WarningFinding(string Level, string Code, string Path, int Line, string Message,
    string Where, string Source, int Count)
{
    public string? Note { get; init; }
    public string? Help { get; init; }
    public string? RiderCategory { get; init; }
}

// Targets are the projects or the solution the build compiled, relative to the solution folder.
// Configuration is null when the projects' own default applied. NotRun names the option that kept the build
// engine from running, `--rider-only`; Succeeded, Errors and Warnings are null then, because no rebuild gave them.
public sealed record BuildCheck(string SdkVersion, string? GlobalJson, string? PinnedSdkVersion, string? Configuration,
    bool? Succeeded, int? Errors, int? Warnings, IReadOnlyList<string> Targets)
{
    public string? NotRun { get; init; }
}

// Origin is tool-manifest or global. Manifest and PinnedVersion are set for a pinned jb.
public sealed record RiderCheck(string Tool, string Version, string Origin, string? Manifest, string? PinnedVersion,
    string? RiderVersion, int Errors, int Warnings, int Suggestions, bool SolutionWideAnalysis,
    IReadOnlyList<string> DisabledSettingsLayers);

// Wall time in seconds, to a tenth. Restore and BuildInPlace come first; then Build, the rebuild that the
// findings come from, and Rider, the reading of the rule inputs and jb, run side by side. Total is the whole
// command, from its start to the report, so it is not the sum of the four. Build is null when no rebuild ran.
public sealed record WarningsSeconds(double Total, double Restore, double BuildInPlace, double? Build, double Rider);

// Verdict is fail when a finding is a warning or an error, else pass. Paths in Findings and Files are relative
// to Root, the solution folder, so two machines report the same values for one commit.
public sealed record WarningsReport(string Solution, string Root, string Verdict, int Errors, int Warnings,
    int Suggestions, bool Gate, IReadOnlyList<string>? Files, BuildCheck Build, RiderCheck Rider,
    IReadOnlyList<string> Notes, IReadOnlyList<WarningFinding> Findings)
{
    // The number of projects whose NoWarn counts: the solution's, or with --files the ones of them that were built
    // for the named files, without the ones that neither engine judged.
    public required int Projects { get; init; }
    // What NoWarn keeps out of both engines. These are no findings and do not change the verdict.
    public required IReadOnlyList<NoWarnId> NoWarn { get; init; }
    public required WarningsSeconds Seconds { get; init; }
}

// Runs both engines that judge a .NET solution and joins what they report: dotnet build (the compiler and the
// analyzers the build loads) and jb inspectcode (ReSharper's inspections, the engine inside Rider). With
// RiderOnly the second one runs alone, and the report says that the first did not.
public static partial class WarningsInspector
{
    public const string RiderOnlyOption = "--rider-only";

    // What a restore or a build in place that fails means with --rider-only: the build it relies on has not
    // succeeded. The default run would go on with warnings left as warnings; this one has no rebuild to list them.
    private const string RiderOnlyStops = "so the solution's own build does not succeed here. " + RiderOnlyOption
        + " is for a caller whose own build, with warnings as errors, has just succeeded, and it leaves no warning a warning to get past a failure: "
        + "run `ref warnings` without " + RiderOnlyOption + " to list the build's findings.";

    // What the rebuild gave: whether it succeeded, its parsed findings and its wall time.
    private readonly record struct Rebuild(bool Succeeded, IReadOnlyList<EngineFinding> Findings, TimeSpan Elapsed);

    private static readonly string[] TargetPatterns = ["*.slnx", "*.sln", "*.csproj", "*.fsproj", "*.vbproj"];
    private static readonly IReadOnlyList<string> DisabledSettingsLayers = SolutionFolder.DisabledSettingsLayers;
    private static readonly StringComparer PathComparer = SolutionFolder.PathComparer;

    // A project that treats warnings as errors stops its build at the first project with a warning, and the
    // projects that reference it are never compiled: their findings would be missing. Given as global
    // properties, these leave every warning a warning. Each one answers another way of asking for errors, and
    // SDK 11.0.101 needs all five (measured on 2026-12-10, docs/REFERENCE.md): the first three reach the compiler
    // and jb, the last two MSBuild's own log. A rule that a rule file sets to `error` is no warning and stays an error.
    private static readonly string[] WarningsStayWarnings =
    [
        "TreatWarningsAsErrors=false", "WarningsAsErrors=", "CodeAnalysisTreatWarningsAsErrors=false",
        "MSBuildTreatWarningsAsErrors=false", "MSBuildWarningsAsErrors="
    ];
    private static readonly string[] BuildWithWarnings = [.. WarningsStayWarnings.Select(property => "-p:" + property)];

    public static async Task<WarningsReport> RunAsync(WarningsOptions options, MachineHost host,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clock = host.Time;
        var started = clock.GetTimestamp();
        if (options is { Gate: true, Suggestions: true })
            throw new InspectionException("invalid-argument", "--gate reports only what fails it, so --all does not apply.");
        var target = ResolveTarget(options.Target, host.CurrentDirectory);
        var root = Path.GetDirectoryName(target)!;
        var files = options.Files.Select(file => SolutionFolder.NamedFile(file, host.CurrentDirectory, root, "--files"))
            .Distinct(PathComparer).Order(StringComparer.Ordinal).ToArray();
        var environment = SolutionFolder.Environment(root);
        // jb reads a project that its solution does not hold from that project's output. For a project run alone
        // with Configuration=Release among the --properties, jb 2026.3.1 read the outputs of the projects it
        // references from Debug, their default, although `dotnet build -c Release` of the project compiles them in
        // Release; with only Release outputs on disk it could not resolve their names. With Configuration=Release
        // in its environment, which MSBuild takes as a property that a project or a global property may still set,
        // it read Release (measured on 2026-12-11). A solution is the other way round, below.
        IReadOnlyDictionary<string, string?> jbEnvironment = options.Configuration is null || SolutionFolder.IsSolution(target) ? environment
            : new Dictionary<string, string?>(environment, StringComparer.Ordinal) { ["Configuration"] = options.Configuration };
        // When one engine cannot run, the other stops: its result would not be reported.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stopped = stop.Token;
        Task<ProcessResult> Start(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
            => host.Run(new(executable, arguments, root, timeout, environment), stopped);

        var preflight = await Task.WhenAll(Start("dotnet", ["--version"], TimeSpan.FromMinutes(1)),
            Start("dotnet", SolutionFolder.LocalToolsCommand, TimeSpan.FromMinutes(1))).ConfigureAwait(false);
        if (preflight[0].ExitCode != 0 || string.IsNullOrWhiteSpace(preflight[0].Output))
            throw new InspectionException("sdk-unavailable", "dotnet could not select an SDK for this folder: " + SolutionFolder.FirstLines(preflight[0]), root);
        var sdkVersion = preflight[0].Output.Trim();
        var pin = SolutionFolder.PinnedJb(preflight[1], root);
        if (pin is null && options.Gate)
            throw new InspectionException("tool-not-pinned",
                $"--gate needs the jb version in the repository: no tool manifest dotnet reads for this folder pins {InspectCodeNotes.ToolPackage}. "
                + $"Add it with `dotnet new tool-manifest` and `dotnet tool install {InspectCodeNotes.ToolPackage}`.", root);
        var (globalJson, pinnedSdk) = SolutionFolder.GlobalJson(root);

        // Rider reads packages, source generators and generated code from the solution's own bin and obj, and a
        // build can read them too (a fixture project that references the solution's outputs, for one). A fresh
        // clone has none, and after an edit they are stale. So the solution is restored and built in place first,
        // as `dotnet build` does it: then a fresh clone's first run gives the result of every later one. The
        // restore reads the packages already on the machine and asks a package source only for one that is missing.
        string[] configuration = options.Configuration is null ? [] : ["-c", options.Configuration];
        string[] restore = ["restore", target, "-nologo", "-v:q", "-p:NuGetAudit=false",
            .. options.Configuration is null ? (string[])[] : ["-p:Configuration=" + options.Configuration]];
        var restoreStarted = clock.GetTimestamp();
        var restored = await Start("dotnet", restore, TimeSpan.FromMinutes(30)).ConfigureAwait(false);
        // A restore warning that the solution treats as an error fails the restore. Without that it is a warning,
        // which the rebuild lists with all the others; the repository's next restore decides for itself again.
        // With --rider-only no rebuild lists it, and a build that has just succeeded restored without it: no second try.
        if (restored.ExitCode != 0 && !options.RiderOnly)
            restored = await Start("dotnet", [.. restore, .. BuildWithWarnings], TimeSpan.FromMinutes(30)).ConfigureAwait(false);
        if (restored.ExitCode != 0)
            throw new InspectionException("restore-failed", options.RiderOnly
                ? $"dotnet restore failed (exit {restored.ExitCode}), {RiderOnlyStops}\n{SolutionFolder.LastLines(restored.Output + "\n" + restored.Error, 15)}"
                : $"dotnet restore failed (exit {restored.ExitCode}), so neither engine could read the solution's packages:\n{SolutionFolder.LastLines(restored.Output + "\n" + restored.Error, 15)}", target);
        var restoreTime = clock.GetElapsedTime(restoreStarted);
        // With --files the builds compile the projects of the named files, so a project that another agent is
        // editing elsewhere in the solution does not stand in the way.
        var buildTargets = BuildTargets(target, root, files);
        ProcessResult? inPlaceFailure = null;
        // The build targets whose folders can hold outputs that the repository's own build does not leave.
        List<string> builtWithWarnings = [];
        var cleaned = false;
        string? run = null;
        try
        {
            run = PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(host.CacheDirectory, "runs",
                $"{Path.GetFileNameWithoutExtension(target)}-{Guid.NewGuid():N}")).FullName);
            // First as the repository builds: no property that would leave the outputs in another state. When the
            // code does not compile, this build fails and the rebuild below reports why. RefTrace's logger, which
            // changes no output, writes down the projects it starts.
            var startedLog = Path.Combine(run, "in-place.jsonl");
            var inPlaceStarted = clock.GetTimestamp();
            foreach (var project in buildTargets) await BuildInPlaceAsync(project).ConfigureAwait(false);
            var judged = JudgedProjects.Of(target, root, files.Length == 0 && inPlaceFailure is null,
                File.Exists(startedLog) ? BuildEvents.Started(await File.ReadAllTextAsync(startedLog, stopped).ConfigureAwait(false)) : []);
            // A build of the solution compiles a project that the solution does not list in that project's default
            // configuration, usually Debug: MSBuild removes Configuration from such a reference. jb read it in the
            // configuration it was given: with -c Release jb 2026.3.1 could not resolve the names of such a project
            // that had only Debug outputs (measured on 2026-12-11). So it is built in place in that one, too.
            List<string> unbuiltForJb = [], builtForJb = [];
            if (options.Configuration is not null && SolutionFolder.IsSolution(target))
                foreach (var project in judged.Unlisted) await BuildForJbAsync(project).ConfigureAwait(false);
            var inPlaceTime = clock.GetElapsedTime(inPlaceStarted);

            // On its own, a project can fail where it builds as a reference: it builds every target framework, and
            // its references hand it no properties. That costs jb its outputs and nothing else, so it is a note.
            async Task BuildForJbAsync(string project)
            {
                string[] arguments = ["build", project, "--no-restore", "-nologo", "-v:q", "-clp:NoSummary", "-tl:off", .. configuration];
                var built = await Start("dotnet", arguments, TimeSpan.FromMinutes(30)).ConfigureAwait(false);
                if (built.ExitCode == 0) return;
                var own = Lines(built).ToHashSet(StringComparer.Ordinal);
                built = await Start("dotnet", [.. arguments, .. BuildWithWarnings], TimeSpan.FromMinutes(30)).ConfigureAwait(false);
                if (built.ExitCode != 0) unbuiltForJb.Add(project);
                else if (!Lines(built).All(line => own.Contains(line) || !WarningLine().IsMatch(line)))
                {
                    builtWithWarnings.Add(project);
                    builtForJb.Add(project);
                }
            }

            async Task BuildInPlaceAsync(string project)
            {
                string[] arguments = ["build", project, "--no-restore", "-nologo", "-v:q", "-clp:NoSummary", "-tl:off", .. configuration, LoggerSwitch(startedLog)];
                var inPlace = await Start("dotnet", arguments, TimeSpan.FromMinutes(30)).ConfigureAwait(false);
                if (inPlace.ExitCode == 0) return;
                // With --rider-only this build repeats the caller's own, which finds nothing to do after it. A
                // failure is no result: nothing is built once more with warnings left as warnings, so nothing
                // stays that the repository's next build could find up to date.
                if (options.RiderOnly)
                    throw new InspectionException("build-failed",
                        $"`dotnet build` in place failed (exit {inPlace.ExitCode}), {RiderOnlyStops}\n{SolutionFolder.LastLines(inPlace.Output + "\n" + inPlace.Error, 15)}", target);
                // A warning that the solution treats as an error fails it too, and then Rider and the rebuild lack
                // the outputs of that project and of every project that references it. So once more with warnings
                // left as warnings. What this build compiles is removed when the run ends, unless each warning it
                // prints was a warning for the solution's own build already: then it compiled nothing that build
                // refuses, as when the code does not compile.
                var own = Lines(inPlace).ToHashSet(StringComparer.Ordinal);
                builtWithWarnings.Add(project);
                inPlace = await Start("dotnet", [.. arguments, .. BuildWithWarnings], TimeSpan.FromMinutes(30)).ConfigureAwait(false);
                if (inPlace.ExitCode != 0) inPlaceFailure ??= inPlace;
                if (Lines(inPlace).All(line => own.Contains(line) || !WarningLine().IsMatch(line))) builtWithWarnings.Remove(project);
            }

            var sarif = Path.Combine(run, "inspectcode.sarif");
            // With --rider-only no rebuild starts, and the run folder gets no build of its own.
            // The trailing separator matters: repositories build paths such as $(ArtifactsPath)bin/ on it.
            var building = options.RiderOnly ? null
                : OrStop(BuildAsync(buildTargets, Directory.CreateDirectory(Path.Combine(run, "build")).FullName + Path.DirectorySeparatorChar,
                    run, root, target, options.Configuration, Start, clock, stopped), stop);

            var inspecting = OrStop(InspectedAsync(), stop);
            // Waits for both, so no process outlives the run folder; the first failure in this order is thrown.
            Task[] engines = building is null ? [inspecting] : [inspecting, building];
            await Task.WhenAll(engines).ConfigureAwait(false);
            var (report, rules, riderTime) = await inspecting.ConfigureAwait(false);
            Rebuild? rebuilt = building is null ? null : await building.ConfigureAwait(false);
            // Both engines have read the solution's outputs.
            if (await CleanInPlaceAsync().ConfigureAwait(false) is { } unclean)
                throw new InspectionException("build-failed",
                    $"`dotnet clean` failed (exit {unclean.ExitCode}) after this command built the solution in place with warnings left as warnings. "
                    + "Those outputs are still there, so the repository's next build can find them up to date and pass where it has to fail: "
                    + $"run `dotnet clean`, then this command again.\n{SolutionFolder.LastLines(unclean.Output + "\n" + unclean.Error, 15)}", target);
            // Without a rebuild the build has no findings in this report. Its build in place succeeded, or the run
            // had ended there, so what the notes say after a build without an error holds.
            var buildSucceeded = rebuilt?.Succeeded ?? true;
            var build = rebuilt?.Findings ?? [];
            var named = files.ToHashSet(PathComparer);
            // An error elsewhere stops the build before it reaches the named files, so it stays in the report.
            if (files.Length != 0)
                build = build.Where(finding => named.Contains(finding.Path) || (!buildSucceeded && finding.Level == "error")).ToArray();

            if (inPlaceFailure is not null && buildSucceeded)
                throw new InspectionException("build-failed",
                    $"`dotnet build` in place failed (exit {inPlaceFailure.ExitCode}), also with warnings left as warnings, although this command's own rebuild succeeded, so the outputs Rider reads can be missing:\n{SolutionFolder.LastLines(inPlaceFailure.Output + "\n" + inPlaceFailure.Error, 15)}", target);
            IReadOnlyList<EngineFinding> rider = files.Length == 0 ? report.Findings
                : report.Findings.Where(finding => named.Contains(finding.Path)).ToArray();
            var rows = DiagnosticRows.Join(build, rider);
            if (options.Gate) rows = rows.Where(row => row.Level is "error" or "warning").ToArray();

            // With --files the note on NoWarn covers the projects that were built for them. A project that the
            // solution does not list was not evaluated, and is not counted as read; one that neither engine judged
            // hides nothing from them.
            var skipped = judged.Skipped.Select(project => SolutionFolder.Shown(project, root)).ToHashSet(PathComparer);
            var builtProjects = buildTargets.Where(SolutionFolder.IsProject).Select(project => SolutionFolder.Shown(project, root)).ToHashSet(PathComparer);
            bool Read(string project) => !skipped.Contains(project) && (builtProjects.Count == 0 || builtProjects.Contains(project));
            var readProjects = rules.Projects.Select(project => SolutionFolder.Shown(project, root)).Count(Read);
            var noWarn = builtProjects.Count == 0 && skipped.Count == 0 ? rules.NoWarn
                : rules.NoWarn.Select(id => id with { Projects = [.. id.Projects.Where(project => Read(project.Path))] })
                    .Where(id => id.Projects.Count != 0).ToArray();

            List<string> InspectArguments(string cacheFolder)
            {
                // Solution-wide analysis is off: it took a first run on a solution of twelve projects from one minute
                // to four, and with a rule set that leaves Rider's .Global inspections off it found nothing more
                // (measured on 2026-12-10). Those inspections are the ones that need it.
                List<string> arguments = ["inspectcode", target, "--no-build", "--no-updates", "--no-swea",
                    $"--severity={(options.Suggestions ? "SUGGESTION" : "WARNING")}", "--format=Sarif", $"--output={sarif}",
                    // jb's cache keeps analyzer results across a rule change, so it belongs to one state of the rule files.
                    $"--caches-home={cacheFolder}",
                    $"--dotnetcoresdk={sdkVersion}", $"--disable-settings-layers={string.Join(';', DisabledSettingsLayers)}"];
                // The same properties as the build's: jb 2026.3.1 reports a compiler or analyzer warning as an error
                // in a project that treats warnings as errors, and as a warning with them (measured on 2026-12-10).
                arguments.Add("--properties=" + string.Join(';',
                    [.. options.Configuration is null ? (string[])[] : ["Configuration=" + options.Configuration], .. WarningsStayWarnings]));
                // --include takes paths relative to the solution folder, separated by ';' (measured with jb 2026.3.1).
                if (files.Length != 0) arguments.Add("--include=" + string.Join(';', files));
                // Projects the solution's build skips; --exclude takes paths as --include does.
                if (judged.Skipped.Count != 0) arguments.Add("--exclude=" + string.Join(';', judged.Excluded(root)));
                return arguments;
            }

            // Rider's time is that of its side of the run: reading the rule inputs, which is an MSBuild evaluation
            // of every project, then jb, then its report.
            async Task<(InspectCodeReport Report, RuleInputState Rules, TimeSpan Elapsed)> InspectedAsync()
            {
                var from = clock.GetTimestamp();
                var state = await RuleInputs.ReadAsync(target, root, options.Configuration, Start).ConfigureAwait(false);
                using var cache = await RuleInputs.AcquireCacheFolderAsync(
                    host.CacheDirectory, pin?.Version ?? "global", target, state.Key,
                    lockTimeout: host.CacheLockTimeout ?? RuleInputs.DefaultCacheLockTimeout,
                    progress: host.Progress ?? Console.Error,
                    cancellationToken: stopped).ConfigureAwait(false);
                var inspected = await InspectAsync(InspectArguments(cache.Folder)).ConfigureAwait(false);
                if (inspected.ExitCode != 0 || !File.Exists(sarif))
                {
                    var text = inspected.Output + "\n" + inspected.Error;
                    throw new InspectionException("inspection-failed",
                        $"jb inspectcode failed (exit {inspected.ExitCode}):\n{SolutionFolder.LastLines(text, 15)}"
                        + (text.Contains("dotnet tool restore", StringComparison.Ordinal) ? "\nRun `dotnet tool restore` in the repository, then this command again." : ""),
                        target);
                }
                return (InspectCodeSarif.Parse(await File.ReadAllTextAsync(sarif, cancellationToken).ConfigureAwait(false), root), state, clock.GetElapsedTime(from));
            }

            var pinned = pin is not null;
            var riderVersion = InspectCodeNotes.RiderVersion(host.RiderApps);
            // Which Rider a machine has installed is no property of the commit, so the gate leaves it out.
            var gap = options.Gate ? "" : InspectCodeNotes.VersionGap(report.ToolName, riderVersion, pinned);
            List<string> notes =
            [
                InspectCodeNotes.KnownFalseFindings(report.ToolName, pinned, updateHint: gap.Length == 0), gap,
                InspectCodeNotes.RiderOnlyErrors(rows, buildSucceeded, judged.Uncompiled.Count == 0 && unbuiltForJb.Count == 0),
                InspectCodeNotes.NamingDefaults(rider), .. judged.Notes(target, root),
                unbuiltForJb.Count == 0 ? "" : $"jb reads {string.Join(", ", unbuiltForJb.Select(project => SolutionFolder.Shown(project, root)))} in {options.Configuration}, "
                    + $"which the solution's build does not compile, and `dotnet build -c {options.Configuration}` of it failed here, also with warnings left as warnings, "
                    + "so names from it can stay unresolved.",
                builtForJb.Count == 0 ? "" : $"This command built {string.Join(", ", builtForJb.Select(project => SolutionFolder.Shown(project, root)))} in place in "
                    + $"{options.Configuration} with warnings left as warnings, for jb to read, and removed those outputs afterwards with `dotnet clean`.",
                pinned ? "" : $"No tool manifest pins {InspectCodeNotes.ToolPackage}, so this run used the global jb, and another machine can report other findings. "
                    + $"Pin it with `dotnet new tool-manifest` and `dotnet tool install {InspectCodeNotes.ToolPackage}`.",
                builtWithWarnings.Count == builtForJb.Count ? "" : "The solution's own `dotnet build` failed, so this command built it in place once more with warnings left "
                    + $"as warnings, for Rider and the rebuild to read. It removed those outputs afterwards with `{string.Join(' ', ["dotnet", "clean", .. configuration])}`: "
                    + "the repository's next build compiles again instead of finding them up to date.",
                buildSucceeded ? "" : "The build failed. A project with an error may stop before every analyzer ran, and the projects that "
                    + "reference it are not compiled, so the build column can be incomplete: fix the errors and run again."
                    + (files.Length == 0 ? "" : " Its errors outside the named files are listed, because they stop the build."),
                pinnedSdk is not null && pinnedSdk != sdkVersion ? $"{globalJson} pins SDK {pinnedSdk}; dotnet selected {sdkVersion}." : ""
            ];
            // A row seen several times at one place counts that often, as in the engines' own totals.
            int Total(string level) => rows.Where(row => row.Level == level).Sum(row => row.Count);
            return new(target, root, rows.Any(row => row.Level is "error" or "warning") ? "fail" : "pass",
                Total("error"), Total("warning"), Total("note"), options.Gate, files.Length == 0 ? null : files,
                new(sdkVersion, globalJson, pinnedSdk, options.Configuration, rebuilt?.Succeeded,
                    rebuilt is null ? null : build.Count(finding => finding.Level == "error"),
                    rebuilt is null ? null : build.Count(finding => finding.Level == "warning"),
                    buildTargets.Select(project => SolutionFolder.Shown(project, root)).ToArray())
                {
                    NotRun = rebuilt is null ? RiderOnlyOption : null
                },
                new(report.ToolName, InspectCodeNotes.ToolVersion(report.ToolName), pinned ? "tool-manifest" : "global",
                    pin is null ? null : SolutionFolder.Shown(pin.Manifest, root), pin?.Version,
                    riderVersion.Length == 0 || options.Gate ? null : riderVersion,
                    rider.Count(finding => finding.Level == "error"), rider.Count(finding => finding.Level == "warning"),
                    rider.Count(finding => finding.Level == "note"), false, DisabledSettingsLayers),
                notes.Where(note => note.Length != 0).ToArray(),
                rows.Select(row => new WarningFinding(row.Level, row.Code, row.Path, row.Line, row.Message, row.Where, row.Origin, row.Count)
                {
                    // A row's note compares it with the build's findings, which a run without the rebuild lacks.
                    Note = row.Note.Length == 0 || rebuilt is null ? null : row.Note,
                    Help = row.Help.Length == 0 ? null : row.Help,
                    RiderCategory = row.Category.Length == 0 ? null : row.Category
                }).ToArray())
            {
                Projects = readProjects,
                NoWarn = noWarn,
                Seconds = new(Seconds(clock.GetElapsedTime(started)), Seconds(restoreTime), Seconds(inPlaceTime),
                    rebuilt is { } timed ? Seconds(timed.Elapsed) : null, Seconds(riderTime))
            };
        }
        finally
        {
            // Also after an engine failed or the run was cancelled. What went wrong before stays the error.
            try { await CleanInPlaceAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is InspectionException or System.ComponentModel.Win32Exception or IOException) { }
            // The rebuild went to a folder of its own so that it writes nothing into the solution; it holds no result.
            try { if (run is not null) Directory.Delete(run, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        // Outputs compiled with warnings left as warnings are up to date for the repository's next build: it
        // skips those projects and passes where it has to fail (measured with SDK 11.0.101 on 2026-12-10).
        // `dotnet clean` removes them, with those of the projects they reference, so that build compiles again.
        // Runs once; returns a clean that failed.
        async Task<ProcessResult?> CleanInPlaceAsync()
        {
            if (cleaned) return null;
            cleaned = true;
            ProcessResult? failed = null;
            foreach (var project in builtWithWarnings)
            {
                // Not stopped with the engines, since it has to run after one of them failed, too.
                var clean = await host.Run(new("dotnet", ["clean", project, "-nologo", "-v:q", "-tl:off", .. configuration], root,
                    TimeSpan.FromMinutes(10), environment), CancellationToken.None).ConfigureAwait(false);
                if (clean.ExitCode != 0) failed ??= clean;
            }
            return failed;
        }

        static double Seconds(TimeSpan time) => Math.Round(time.TotalSeconds, 1);

        static IEnumerable<string> Lines(ProcessResult result)
            => (result.Output + "\n" + result.Error).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        async Task<ProcessResult> InspectAsync(IReadOnlyList<string> arguments)
        {
            Task<ProcessResult> Jb(string executable, IReadOnlyList<string> line)
                => host.Run(new(executable, line, root, RuleInputs.DefaultCacheLockTimeout, jbEnvironment), stopped);
            if (pin is not null) return await Jb("dotnet", ["tool", "run", "jb", "--", .. arguments]).ConfigureAwait(false);
            try { return await Jb("jb", arguments).ConfigureAwait(false); }
            catch (System.ComponentModel.Win32Exception)
            {
                throw new InspectionException("tool-unavailable",
                    $"`jb` is not on PATH and no tool manifest pins it. Add it to the repository with `dotnet new tool-manifest` and `dotnet tool install {InspectCodeNotes.ToolPackage}`.");
            }
        }

        static async Task<T> OrStop<T>(Task<T> engine, CancellationTokenSource stop)
        {
            try { return await engine.ConfigureAwait(false); }
            catch
            {
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    // A warning as MSBuild prints it, with or without a file, a subcategory or a code: `A.cs(7,13): warning CS0168: …`.
    [GeneratedRegex(@":\s*(?:\w+\s+)?warning\s", RegexOptions.CultureInvariant)]
    private static partial Regex WarningLine();

    // A .slnx, .sln or project file, or a folder that holds exactly one of the first kind it has.
    public static string ResolveTarget(string argument, string currentDirectory)
    {
        var path = PathSpelling.RealPath(Path.GetFullPath(argument, currentDirectory));
        if (File.Exists(path))
        {
            if (!TargetPatterns.Contains("*" + Path.GetExtension(path).ToLowerInvariant(), StringComparer.Ordinal))
                throw new InspectionException("invalid-argument", "Expected a .slnx or .sln solution, a project file, or a folder with one.", path);
            return path;
        }
        if (!Directory.Exists(path)) throw new InspectionException("path-not-found", "The solution or folder does not exist.", path);
        foreach (var pattern in TargetPatterns)
        {
            var found = Directory.EnumerateFiles(path, pattern).Order(StringComparer.Ordinal).ToArray();
            if (found.Length == 1) return found[0];
            if (found.Length > 1)
                throw new InspectionException("ambiguous-project", $"This folder has several {pattern} files; name one.", path, found);
        }
        throw new InspectionException("project-not-found", "No .slnx, .sln or project file in this folder.", path);
    }

    // With --files the build compiles the nearest project above each file, with what that project references.
    // A file with no single project above it sends the build back to the whole target.
    private static IReadOnlyList<string> BuildTargets(string target, string root, IReadOnlyList<string> files)
    {
        if (files.Count == 0 || !SolutionFolder.IsSolution(target)) return [target];
        SortedSet<string> projects = new(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var path = Path.GetFullPath(file, root);
            string? project = SolutionFolder.IsProject(path) ? path : null;
            for (var folder = Path.GetDirectoryName(path); project is null && folder is not null && SolutionFolder.IsWithin(folder, root); folder = Path.GetDirectoryName(folder))
            {
                var found = Directory.EnumerateFiles(folder).Where(SolutionFolder.IsProject).ToArray();
                if (found.Length > 1) return [target];
                if (found.Length == 1) project = found[0];
            }
            if (project is null) return [target];
            projects.Add(project);
        }
        return [.. projects];
    }

    private static string LoggerAssembly => Path.Combine(AppContext.BaseDirectory, DiagnosticLog.AssemblyFile);

    // RefTrace's logger writing to file. Both paths are quoted, since MSBuild splits the switch at commas and semicolons.
    internal static string LoggerSwitch(string file) => $"-logger:{DiagnosticLog.LoggerType},\"{LoggerAssembly}\";\"{file}\"";

    // Every build is a full rebuild: an incremental build that compiles nothing raises no warnings.
    // EnforceCodeStyleInBuild runs the SDK's code-style analyzers (IDE rules) in the build, too. NuGetAudit asks
    // the package source for known vulnerabilities, whose answer changes with the day and the network; it is off,
    // so one commit gets one answer. Warnings stay warnings, so the build reaches every project. The findings
    // come from RefTrace's logger, which writes each warning and error as MSBuild raises it; the console text is
    // kept for a build that fails without one. Elapsed is the time the builds ran.
    private static async Task<Rebuild> BuildAsync(IReadOnlyList<string> targets,
        string artifacts, string run, string root, string solutionTarget, string? configuration,
        Func<string, IReadOnlyList<string>, TimeSpan, Task<ProcessResult>> start,
        TimeProvider clock, CancellationToken stopped)
    {
        var succeeded = true;
        var elapsed = TimeSpan.Zero;
        System.Text.StringBuilder console = new(), events = new();
        List<(string Target, string File, bool Succeeded)> logs = [];
        foreach (var (index, target) in targets.Index())
        {
            var raised = Path.Combine(run, $"build-{index}.jsonl");
            List<string> arguments = ["build", target, "--no-incremental", "-nologo", "-v:q", "-clp:NoSummary", "-tl:off",
                // MSBuild splits both switches at commas and semicolons, which a folder's name can have. Measured
                // with SDK 11.0.101 on 2026-12-10: MSB1006 for such a property value and MSB1021 for such a logger
                // path; the property takes them as %2C and %3B, the logger switch in quotes.
                "-p:EnforceCodeStyleInBuild=true", "-p:NuGetAudit=false", $"-p:ArtifactsPath={PropertyValue(artifacts)}", .. BuildWithWarnings,
                LoggerSwitch(raised)];
            if (configuration is not null) arguments.AddRange(["-c", configuration]);
            var from = clock.GetTimestamp();
            var result = await start("dotnet", arguments, TimeSpan.FromMinutes(30)).ConfigureAwait(false);
            elapsed += clock.GetElapsedTime(from);
            succeeded &= result.ExitCode == 0;
            console.Append(result.Output).Append('\n').Append(result.Error).Append('\n');
            logs.Add((target, raised, result.ExitCode == 0));
        }
        foreach (var log in logs)
        {
            // The logger creates the file when the build starts. A build that succeeds without it says nothing
            // about its warnings; one that fails without it is reported with its console text.
            if (File.Exists(log.File)) events.Append(await File.ReadAllTextAsync(log.File, stopped).ConfigureAwait(false)).Append('\n');
            else if (log.Succeeded)
                throw new InspectionException("build-failed", $"dotnet build succeeded without loading RefTrace's logger ({LoggerAssembly}), so its warnings are not known.", log.Target);
        }
        var findings = BuildEvents.Parse(events.ToString(), root);
        if (!succeeded && findings.All(finding => finding.Level != "error"))
            throw new InspectionException("build-failed",
                $"dotnet build failed without a diagnostic:\n{SolutionFolder.LastLines(console.ToString(), 15)}", solutionTarget);
        return new(succeeded, findings, elapsed);

        static string PropertyValue(string text) => text.Replace("%", "%25").Replace(";", "%3B").Replace(",", "%2C");
    }
}
