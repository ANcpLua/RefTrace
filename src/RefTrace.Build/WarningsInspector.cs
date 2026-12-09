using System.Text.Json;
using RefTrace.Core;

namespace RefTrace.Build;

public sealed record WarningsOptions(string Target, IReadOnlyList<string> Files, bool Gate = false,
    bool Suggestions = false, string? Configuration = null);

public sealed record ProcessRequest(string Executable, IReadOnlyList<string> Arguments, string Directory,
    TimeSpan Timeout, IReadOnlyDictionary<string, string?> Environment);

// What the command takes from the machine. Tests replace the processes, the cache and the Rider installation.
public sealed record WarningsHost
{
    public Func<ProcessRequest, CancellationToken, Task<ProcessResult>> Run { get; init; } = (request, token) =>
        ProcessCapture.RunAsync(request.Executable, request.Arguments, request.Directory, request.Timeout, token, request.Environment);
    // Rider's caches stay here between runs; each run's build goes to a folder below it that the run deletes.
    public string CacheDirectory { get; init; } = DefaultCacheDirectory();
    public IReadOnlyList<string> RiderApps { get; init; } = InspectCodeNotes.DefaultRiderApps();
    public string CurrentDirectory { get; init; } = Directory.GetCurrentDirectory();

    private static string DefaultCacheDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Caches", "RefTrace");
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RefTrace", "Cache");
        return Path.Combine(Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: not 0 } cache ? cache : Path.Combine(home, ".cache"), "RefTrace");
    }
}

public sealed record WarningFinding(string Level, string Code, string Path, int Line, string Message,
    string Where, string Source, int Count)
{
    public string? Note { get; init; }
    public string? Help { get; init; }
    public string? RiderCategory { get; init; }
}

// Targets are the projects or the solution the build compiled, relative to the solution folder.
// Configuration is null when the projects' own default applied.
public sealed record BuildCheck(string SdkVersion, string? GlobalJson, string? PinnedSdkVersion, string? Configuration,
    bool Succeeded, int Errors, int Warnings, IReadOnlyList<string> Targets);

// Origin is tool-manifest or global. Manifest and PinnedVersion are set for a pinned jb.
public sealed record RiderCheck(string Tool, string Version, string Origin, string? Manifest, string? PinnedVersion,
    string? RiderVersion, int Errors, int Warnings, int Suggestions, bool SolutionWideAnalysis,
    IReadOnlyList<string> DisabledSettingsLayers);

// Verdict is fail when a finding is a warning or an error, else pass. Paths in Findings and Files are relative
// to Root, the solution folder, so two machines report the same values for one commit.
public sealed record WarningsReport(string Solution, string Root, string Verdict, int Errors, int Warnings,
    int Suggestions, bool Gate, IReadOnlyList<string>? Files, BuildCheck Build, RiderCheck Rider,
    IReadOnlyList<string> Notes, IReadOnlyList<WarningFinding> Findings);

// Runs both engines that judge a .NET solution and joins what they report: dotnet build (the compiler and the
// analyzers the build loads) and jb inspectcode (ReSharper's inspections, the engine inside Rider).
public static class WarningsInspector
{
    // The team-shared layers (solution and project .DotSettings) count; what one machine saved does not.
    private static readonly IReadOnlyList<string> DisabledSettingsLayers =
        ["GlobalAll", "GlobalPerProduct", "SolutionPersonal", "ProjectPersonal"];

    private static readonly string[] TargetPatterns = ["*.slnx", "*.sln", "*.csproj", "*.fsproj", "*.vbproj"];
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public static async Task<WarningsReport> RunAsync(WarningsOptions options, WarningsHost host,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (options is { Gate: true, Suggestions: true })
            throw new InspectionException("invalid-argument", "--gate reports only what fails it, so --all does not apply.");
        var target = ResolveTarget(options.Target, host.CurrentDirectory);
        var root = Path.GetDirectoryName(target)!;
        var files = options.Files.Select(file => NamedFile(file, host.CurrentDirectory, root))
            .Distinct(PathComparer).Order(StringComparer.Ordinal).ToArray();
        // English messages, so every machine reports the same text for one commit. MSBuild reads PWD.
        Dictionary<string, string?> environment = new(StringComparer.Ordinal)
        {
            ["DOTNET_CLI_UI_LANGUAGE"] = "en", ["DOTNET_NOLOGO"] = "1", ["PWD"] = root
        };
        // When one engine cannot run, the other stops: its result would not be reported.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stopped = stop.Token;
        Task<ProcessResult> Start(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
            => host.Run(new(executable, arguments, root, timeout, environment), stopped);

        var preflight = await Task.WhenAll(Start("dotnet", ["--version"], TimeSpan.FromMinutes(1)),
            Start("dotnet", ["tool", "list", "--local", "--format", "json"], TimeSpan.FromMinutes(1))).ConfigureAwait(false);
        if (preflight[0].ExitCode != 0 || string.IsNullOrWhiteSpace(preflight[0].Output))
            throw new InspectionException("sdk-unavailable", "dotnet could not select an SDK for this folder: " + FirstLines(preflight[0]), root);
        var sdkVersion = preflight[0].Output.Trim();
        var pin = PinnedJb(preflight[1], root);
        if (pin is null && options.Gate)
            throw new InspectionException("tool-not-pinned",
                $"--gate needs the jb version in the repository: no tool manifest dotnet reads for this folder pins {InspectCodeNotes.ToolPackage}. "
                + $"Add it with `dotnet new tool-manifest` and `dotnet tool install {InspectCodeNotes.ToolPackage}`.", root);
        var (globalJson, pinnedSdk) = GlobalJson(root);

        var run = PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(host.CacheDirectory, "runs",
            $"{Path.GetFileNameWithoutExtension(target)}-{Guid.NewGuid():N}")).FullName);
        try
        {
            // The trailing separator matters: repositories build paths such as $(ArtifactsPath)bin/ on it.
            var artifacts = Directory.CreateDirectory(Path.Combine(run, "build")).FullName + Path.DirectorySeparatorChar;
            var sarif = Path.Combine(run, "inspectcode.sarif");
            var buildTargets = BuildTargets(target, root, files);
            var building = OrStop(BuildAsync(buildTargets, artifacts, options.Configuration, Start), stop);

            List<string> inspect = ["inspectcode", target, "--no-build", "--no-updates", "--swea",
                $"--severity={(options.Suggestions ? "SUGGESTION" : "WARNING")}", "--format=Sarif", $"--output={sarif}",
                $"--caches-home={Path.Combine(host.CacheDirectory, "inspectcode", pin?.Version ?? "global")}",
                $"--dotnetcoresdk={sdkVersion}", $"--disable-settings-layers={string.Join(';', DisabledSettingsLayers)}"];
            if (options.Configuration is not null) inspect.Add($"--properties=Configuration={options.Configuration}");
            // --include takes paths relative to the solution folder, separated by ';' (measured with jb 2026.3.1).
            if (files.Length != 0) inspect.Add("--include=" + string.Join(';', files));
            var inspecting = OrStop(InspectAsync(inspect), stop);
            // Waits for both, so no process outlives the run folder; the first failure in this order is thrown.
            await Task.WhenAll(inspecting, building).ConfigureAwait(false);
            var inspected = await inspecting.ConfigureAwait(false);
            var (buildSucceeded, buildText) = await building.ConfigureAwait(false);

            if (inspected.ExitCode != 0 || !File.Exists(sarif))
            {
                var text = inspected.Output + "\n" + inspected.Error;
                throw new InspectionException("inspection-failed",
                    $"jb inspectcode failed (exit {inspected.ExitCode}):\n{LastLines(text, 15)}"
                    + (text.Contains("dotnet tool restore", StringComparison.Ordinal) ? "\nRun `dotnet tool restore` in the repository, then this command again." : ""),
                    target);
            }
            var report = InspectCodeSarif.Parse(await File.ReadAllTextAsync(sarif, cancellationToken).ConfigureAwait(false), root);
            var build = BuildOutput.Parse(buildText, root);
            if (!buildSucceeded && build.All(finding => finding.Level != "error"))
                throw new InspectionException("build-failed",
                    $"dotnet build failed without a diagnostic:\n{LastLines(buildText, 15)}", target);

            IReadOnlyList<EngineFinding> rider = report.Findings;
            if (files.Length != 0)
            {
                var named = files.ToHashSet(PathComparer);
                rider = rider.Where(finding => named.Contains(finding.Path)).ToArray();
                // An error elsewhere stops the build before it reaches the named files, so it stays in the report.
                build = build.Where(finding => named.Contains(finding.Path) || (!buildSucceeded && finding.Level == "error")).ToArray();
            }
            var rows = DiagnosticRows.Join(build, rider);
            if (options.Gate) rows = rows.Where(row => row.Level is "error" or "warning").ToArray();

            var pinned = pin is not null;
            var riderVersion = InspectCodeNotes.RiderVersion(host.RiderApps);
            // Which Rider a machine has installed is no property of the commit, so the gate leaves it out.
            var gap = options.Gate ? "" : InspectCodeNotes.VersionGap(report.ToolName, riderVersion, pinned);
            List<string> notes =
            [
                InspectCodeNotes.KnownFalseFindings(report.ToolName, pinned, updateHint: gap.Length == 0), gap,
                InspectCodeNotes.StaleOutputs(rows, buildSucceeded), InspectCodeNotes.NamingDefaults(rider),
                pinned ? "" : $"No tool manifest pins {InspectCodeNotes.ToolPackage}, so this run used the global jb, and another machine can report other findings. "
                    + $"Pin it with `dotnet new tool-manifest` and `dotnet tool install {InspectCodeNotes.ToolPackage}`.",
                buildSucceeded ? "" : "The build failed. A failed build may stop before every analyzer ran, so the build column can be incomplete."
                    + (files.Length == 0 ? "" : " Its errors outside the named files are listed, because they stop the build."),
                pinnedSdk is not null && pinnedSdk != sdkVersion ? $"{globalJson} pins SDK {pinnedSdk}; dotnet selected {sdkVersion}." : ""
            ];
            // A row seen several times at one place counts that often, as in the engines' own totals.
            int Total(string level) => rows.Where(row => row.Level == level).Sum(row => row.Count);
            return new(target, root, rows.Any(row => row.Level is "error" or "warning") ? "fail" : "pass",
                Total("error"), Total("warning"), Total("note"), options.Gate, files.Length == 0 ? null : files,
                new(sdkVersion, globalJson, pinnedSdk, options.Configuration, buildSucceeded,
                    build.Count(finding => finding.Level == "error"), build.Count(finding => finding.Level == "warning"),
                    buildTargets.Select(project => Shown(project, root)).ToArray()),
                new(report.ToolName, InspectCodeNotes.ToolVersion(report.ToolName), pinned ? "tool-manifest" : "global",
                    pin is null ? null : Shown(pin.Value.Manifest, root), pin?.Version,
                    riderVersion.Length == 0 || options.Gate ? null : riderVersion,
                    rider.Count(finding => finding.Level == "error"), rider.Count(finding => finding.Level == "warning"),
                    rider.Count(finding => finding.Level == "note"), true, DisabledSettingsLayers),
                notes.Where(note => note.Length != 0).ToArray(),
                rows.Select(row => new WarningFinding(row.Level, row.Code, row.Path, row.Line, row.Message, row.Where, row.Origin, row.Count)
                {
                    Note = row.Note.Length == 0 ? null : row.Note,
                    Help = row.Help.Length == 0 ? null : row.Help,
                    RiderCategory = row.Category.Length == 0 ? null : row.Category
                }).ToArray());
        }
        finally
        {
            // The build went to a folder of its own so that it writes nothing into the solution; it holds no result.
            try { Directory.Delete(run, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        async Task<ProcessResult> InspectAsync(IReadOnlyList<string> arguments)
        {
            if (pin is not null) return await Start("dotnet", ["tool", "run", "jb", "--", .. arguments], TimeSpan.FromHours(1)).ConfigureAwait(false);
            try { return await Start("jb", arguments, TimeSpan.FromHours(1)).ConfigureAwait(false); }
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

    // The name of a file given with --files, relative to the solution folder.
    private static string NamedFile(string file, string currentDirectory, string root)
    {
        var path = PathSpelling.RealPath(Path.GetFullPath(file, currentDirectory));
        if (!File.Exists(path)) throw new InspectionException("file-not-found", "A file named with --files does not exist.", path);
        var relative = Path.GetRelativePath(root, path);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new InspectionException("invalid-argument", $"A file named with --files lies outside {root}, the solution's folder.", path);
        return relative.Replace('\\', '/');
    }

    // With --files the build compiles the nearest project above each file, with what that project references.
    // A file with no single project above it sends the build back to the whole target.
    private static IReadOnlyList<string> BuildTargets(string target, string root, IReadOnlyList<string> files)
    {
        if (files.Count == 0 || !IsSolution(target)) return [target];
        SortedSet<string> projects = new(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var path = Path.GetFullPath(file, root);
            string? project = IsProject(path) ? path : null;
            for (var folder = Path.GetDirectoryName(path); project is null && folder is not null && IsWithin(folder, root); folder = Path.GetDirectoryName(folder))
            {
                var found = Directory.EnumerateFiles(folder).Where(IsProject).ToArray();
                if (found.Length > 1) return [target];
                if (found.Length == 1) project = found[0];
            }
            if (project is null) return [target];
            projects.Add(project);
        }
        return [.. projects];
    }

    // Every build is a full rebuild: an incremental build that compiles nothing prints no warnings.
    // EnforceCodeStyleInBuild runs the SDK's code-style analyzers (IDE rules) in the build, too. NuGetAudit asks
    // the package source for known vulnerabilities, whose answer changes with the day and the network; it is off,
    // so one commit gets one answer.
    private static async Task<(bool Succeeded, string Output)> BuildAsync(IReadOnlyList<string> targets, string artifacts,
        string? configuration, Func<string, IReadOnlyList<string>, TimeSpan, Task<ProcessResult>> start)
    {
        var succeeded = true;
        var output = new System.Text.StringBuilder();
        foreach (var target in targets)
        {
            List<string> arguments = ["build", target, "--no-incremental", "-nologo", "-v:q", "-clp:NoSummary", "-tl:off",
                "-p:EnforceCodeStyleInBuild=true", "-p:NuGetAudit=false", $"-p:ArtifactsPath={artifacts}"];
            if (configuration is not null) arguments.AddRange(["-c", configuration]);
            var result = await start("dotnet", arguments, TimeSpan.FromMinutes(30)).ConfigureAwait(false);
            succeeded &= result.ExitCode == 0;
            output.Append(result.Output).Append('\n').Append(result.Error).Append('\n');
        }
        return (succeeded, output.ToString());
    }

    // The jb that dotnet resolves for this folder, as `dotnet tool list --local` reports it.
    private static (string Version, string Manifest)? PinnedJb(ProcessResult listing, string root)
    {
        try
        {
            using var document = JsonDocument.Parse(listing.Output);
            if (listing.ExitCode == 0 && document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("data", out var tools) && tools.ValueKind == JsonValueKind.Array)
            {
                foreach (var tool in tools.EnumerateArray())
                    if (string.Equals(Text(tool, "packageId"), InspectCodeNotes.ToolPackage, StringComparison.OrdinalIgnoreCase)
                        && Text(tool, "version") is { } pinned && Text(tool, "manifest") is { } path)
                        return (pinned, path);
                return null;
            }
        }
        catch (JsonException) { }
        throw new InspectionException("sdk-unavailable", "dotnet could not list the local tools of this folder: " + FirstLines(listing), root);
    }

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    // The global.json the SDK uses for root, the first one up the folders, and the SDK version it pins.
    private static (string? Path, string? Version) GlobalJson(string root)
    {
        for (var folder = root; folder is not null; folder = Path.GetDirectoryName(folder))
        {
            var path = Path.Combine(folder, "global.json");
            if (!File.Exists(path)) continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                return (Shown(path, root), document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("sdk", out var sdk) ? Text(sdk, "version") : null);
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { return (Shown(path, root), null); }
        }
        return (null, null);
    }

    // A path as the report names it: relative to the solution folder, with .. for a parent folder.
    private static string Shown(string path, string root) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static bool IsWithin(string folder, string root)
        => folder.Length >= root.Length && folder.StartsWith(root, PathComparison)
            && (folder.Length == root.Length || folder[root.Length] == Path.DirectorySeparatorChar);

    private static bool IsSolution(string path) => Path.GetExtension(path).ToLowerInvariant() is ".slnx" or ".sln";
    private static bool IsProject(string path) => Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj";

    private static string FirstLines(ProcessResult result)
        => string.Join(" / ", (result.Output + "\n" + result.Error).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(5));

    private static string LastLines(string text, int count)
        => string.Join('\n', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd()).TakeLast(count));
}
