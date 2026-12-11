using System.Text.Json;
using RefTrace.Core;

namespace RefTrace.Build;

public sealed record SuppressionsOptions(string Target, bool Gate = false, bool Measure = false, bool Online = false, string? Configuration = null);

// A warning or an error that a suppression keeps out of the engines' reports. Engine is build or rider.
public sealed record HiddenFinding(string Code, string Path, int Line, string Level, string Message, string Engine);

// A trigger with what the run found: State is met, not-met, unchecked (an issue without --online) or failed (the
// tracker gave no answer); Detail says what the tool compared.
public sealed record TriggerCheck(string Text, string Kind, string State, string Detail);

// One suppression and its category: dead (it hides no warning or error), fixable (it hides some and names no
// reason to stay), unannotated (not measured, and it names no reason to stay), ready (unavoidable, and a trigger
// is met), refactor or unavoidable (annotated and kept). Fails is true for the first four, unless NotJudged says why
// the gate leaves it out: generated code, or a file that no build of the solution compiles.
public sealed record SuppressionRow(string Category, string Form, string Path, int Line, string Id, string Text, bool Fails)
{
    public string? NotJudged { get; init; }
    // Warnings and errors it hides; null when the run did not measure it, and Unmeasured says why.
    public int? Hides { get; init; }
    public string? Unmeasured { get; init; }
    public IReadOnlyList<HiddenFinding>? Hidden { get; init; }
    public string? Kind { get; init; }
    public string? Reason { get; init; }
    public IReadOnlyList<TriggerCheck>? Triggers { get; init; }
    // Why the text next to it is no annotation.
    public string? Problem { get; init; }
}

// Wall time in seconds, to a tenth: the measuring build, and with --measure the copy's build and Rider.
public sealed record SuppressionsSeconds(double Total, double Build, double Copy, double Rider);

// Verdict is fail when a suppression fails the gate, incomplete when a trigger could not be checked, else pass.
public sealed record SuppressionsReport(string Solution, string Root, string Verdict, bool Gate, bool Measured, bool Online,
    string SdkVersion, string? GlobalJson, string? Configuration, string? RiderTool, IReadOnlyList<string> Notes,
    IReadOnlyList<SuppressionRow> Suppressions)
{
    public required IReadOnlyDictionary<string, int> Counts { get; init; }
    public required SuppressionsSeconds Seconds { get; init; }
}

// `ref suppressions`: every suppression of a solution, what it hides, and whether it can go. One build measures
// the compiler's suppressions: with an ErrorLog, the C# compiler writes each diagnostic that a `#pragma` or a
// [SuppressMessage] hides into its SARIF log with a `suppressions` entry (SDK 11.0.101, 2026-12-11), and the same
// build, with each project's NoWarn emptied down to the SDK's own IDs, reports what NoWarn hid. ReSharper comments
// and lowered rule keys need a second build and jb in a copy where they are removed (--measure).
public static partial class SuppressionsInspector
{
    public const string Dead = "dead";
    public const string Fixable = "fixable";
    public const string Unannotated = "unannotated";
    public const string Ready = "ready";
    public const string Refactor = "refactor";
    public const string Unavoidable = "unavoidable";
    public static readonly IReadOnlyList<string> Categories = [Dead, Fixable, Unannotated, Ready, Refactor, Unavoidable];
    private static readonly HashSet<string> Failing = [with(StringComparer.Ordinal), Dead, Fixable, Unannotated, Ready];

    private static readonly HashSet<string> SkippedFolders =
        [with(StringComparer.OrdinalIgnoreCase), ".git", ".vs", ".idea", ".venv", "node_modules", "bin", "obj", "artifacts"];

    // What NoWarn hides of these the measuring build cannot show: MSBuild and the SDK raise MSB and NETSDK warnings
    // from MSBuildWarningsAsMessages, which NoWarn filled while the project was evaluated, and NU1900 to NU1904 come
    // from NuGet's audit, which the build switches off so that one commit gets one answer.
    private static readonly (string Prefix, string Why)[] UnmeasuredNoWarn =
    [
        ("MSB", "MSBuild and the SDK raise these IDs before the build can empty NoWarn"),
        ("NETSDK", "MSBuild and the SDK raise these IDs before the build can empty NoWarn"),
        ("NU190", "NuGet's audit IDs, which the measuring build switches off (NuGetAudit=false)")
    ];

    // The properties that leave every warning a warning, as `ref warnings` passes them.
    private static readonly string[] WarningsStayWarnings =
    [
        "-p:TreatWarningsAsErrors=false", "-p:WarningsAsErrors=", "-p:CodeAnalysisTreatWarningsAsErrors=false",
        "-p:MSBuildTreatWarningsAsErrors=false", "-p:MSBuildWarningsAsErrors="
    ];

    public static async Task<SuppressionsReport> RunAsync(SuppressionsOptions options, MachineHost host, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clock = host.Time;
        var started = clock.GetTimestamp();
        var target = WarningsInspector.ResolveTarget(options.Target, host.CurrentDirectory);
        var root = Path.GetDirectoryName(target)!;
        var environment = SolutionFolder.Environment(root);
        Task<ProcessResult> Start(string executable, IReadOnlyList<string> arguments, string directory, TimeSpan timeout)
            => host.Run(new(executable, arguments, directory, timeout, environment), cancellationToken);

        var preflight = await Task.WhenAll(Start("dotnet", ["--version"], root, TimeSpan.FromMinutes(1)),
            Start("dotnet", SolutionFolder.LocalToolsCommand, root, TimeSpan.FromMinutes(1))).ConfigureAwait(false);
        if (preflight[0].ExitCode != 0 || string.IsNullOrWhiteSpace(preflight[0].Output))
            throw new InspectionException("sdk-unavailable", "dotnet could not select an SDK for this folder: " + SolutionFolder.FirstLines(preflight[0]), root);
        var sdkVersion = preflight[0].Output.Trim();
        var tools = SolutionFolder.LocalTools(preflight[1]) ?? [];
        var pin = tools.FirstOrDefault(tool => string.Equals(tool.PackageId, InspectCodeNotes.ToolPackage, StringComparison.OrdinalIgnoreCase));
        if (options is { Measure: true, Gate: true } && pin is null)
            throw new InspectionException("tool-not-pinned",
                $"--gate with --measure needs the jb version in the repository: no tool manifest dotnet reads for this folder pins {InspectCodeNotes.ToolPackage}.", root);
        var (globalJson, pinnedSdk) = SolutionFolder.GlobalJson(root);
        var top = RepositoryTop(root);
        var inventory = Inventory(root, top);

        string? run = null, copyTop = null;
        try
        {
            run = PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(host.CacheDirectory, "runs",
                $"suppressions-{Path.GetFileNameWithoutExtension(target)}-{Guid.NewGuid():N}")).FullName);
            var buildFrom = clock.GetTimestamp();
            // A build can read the solution's own outputs, as a project that embeds another one's DLL from its bin
            // folder does (dotcov, 2026-12-11), and a fresh clone has none. So the solution is built in place first,
            // as the repository builds it, the way `ref warnings` does. Its result is no measurement: when it fails,
            // the measuring build reports why.
            await Start("dotnet", ["build", target, "-nologo", "-v:q", "-clp:NoSummary", "-tl:off",
                .. options.Configuration is null ? (string[])[] : ["-c", options.Configuration]], root, TimeSpan.FromMinutes(30)).ConfigureAwait(false);
            var measured = await BuildAsync(target, root, Path.Combine(run, "build"), artifacts: true, options.Configuration, Start).ConfigureAwait(false);
            var buildTime = clock.GetElapsedTime(buildFrom);
            // The SDK writes <project>.GeneratedMSBuildEditorConfig.editorconfig below the build's own output, here
            // outside the solution's folder; it decides no severity and is no file of the shared rule set. It also
            // names a .globalconfig in every folder above a project, also where there is none (SDK 11.0.101).
            var setFiles = measured.Records.SelectMany(record => record.RuleFiles)
                .Where(file => DiagnosticSources.Within(file, root) is null && !SolutionFolder.IsWithin(file, run)
                    && !file.EndsWith(".GeneratedMSBuildEditorConfig.editorconfig", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(file) && ProjectSuppressions.IsGlobal(file))
                .Distinct(SolutionFolder.PathComparer).Order(StringComparer.Ordinal).ToArray();
            var lowered = ProjectSuppressions.Lowered(inventory.OwnRuleFiles, setFiles, root).ToArray();
            List<Suppression> all = [.. inventory.Source, .. inventory.NoWarn, .. lowered, .. inventory.Accepted];
            Attribution attribution = new(all, inventory.Types);
            attribution.FromBuild(measured, root);

            string? riderTool = null;
            string[] lostSet = [];
            TimeSpan copyTime = TimeSpan.Zero, riderTime = TimeSpan.Zero;
            if (options.Measure)
            {
                var copyFrom = clock.GetTimestamp();
                copyTop = PathSpelling.RealPath(Directory.CreateTempSubdirectory("reftrace-copy-").FullName);
                var copyRoot = await CopyAsync(root, copyTop, run, all, Start).ConfigureAwait(false);
                var copyTarget = Path.Combine(copyRoot, Path.GetFileName(target));
                var copied = await BuildAsync(copyTarget, copyRoot, Path.Combine(run, "copy-build"), artifacts: false, options.Configuration, Start).ConfigureAwait(false);
                copyTime = clock.GetElapsedTime(copyFrom);
                // The shared rule set reaches the build from outside the repository, usually from a package. One that
                // a path outside the copied files names is missing in the copy, whose rules are then not the set.
                var copySet = copied.Records.SelectMany(record => record.RuleFiles).ToHashSet(SolutionFolder.PathComparer);
                // The two builds may differ in this only where a set file lies outside both of them.
                lostSet = [.. setFiles.Where(file => !copySet.Contains(file))];
                if (lostSet.Length == 0) attribution.FromCopy(copied, copyRoot);
                var riderFrom = clock.GetTimestamp();
                var report = await InspectAsync(copyTarget, copyRoot, copyTop, sdkVersion, pin, options.Configuration, Start, cancellationToken).ConfigureAwait(false);
                riderTime = clock.GetElapsedTime(riderFrom);
                riderTool = report.ToolName;
                attribution.FromRider(report.Findings);
            }

            var facts = Facts.Of(measured, sdkVersion, tools, root);
            List<SuppressionRow> rows = [];
            var incomplete = false;
            foreach (var suppression in all.OrderBy(item => item.Path, StringComparer.Ordinal).ThenBy(item => item.Line).ThenBy(item => item.Id, StringComparer.Ordinal))
            {
                var row = await ClassifyAsync(suppression, attribution, facts, options, lostSet, host, cancellationToken).ConfigureAwait(false);
                incomplete |= row.Triggers?.Any(trigger => trigger.State == "failed") == true;
                rows.Add(row);
            }

            List<string> notes = [];
            if (attribution.Unmatched.Count != 0)
                notes.Add($"{Plural(attribution.Unmatched.Count, "finding")} that the compiler names as hidden by a #pragma or a [SuppressMessage] matched none read here, "
                    + $"so no suppression is called dead for them: {string.Join(", ", attribution.Unmatched.Take(3).Select(finding => $"{finding.Code} at {finding.Path}:{finding.Line}"))}"
                    + (attribution.Unmatched.Count > 3 ? ", …" : ""));
            foreach (var group in rows.Where(row => row.Unmeasured is not null && row.NotJudged is null).GroupBy(row => row.Unmeasured!, StringComparer.Ordinal))
                notes.Add($"Not measured: {string.Join(", ", group.GroupBy(row => row.Form).Select(form => Plural(form.Count(), FormName(form.Key))))}; {group.Key}.");
            var uncheckedIssues = rows.Sum(row => row.Triggers?.Count(trigger => trigger.State == "unchecked") ?? 0);
            if (uncheckedIssues != 0) notes.Add($"{Plural(uncheckedIssues, "issue trigger")} not checked: --online asks GitHub or YouTrack whether the issue is closed.");
            if (pinnedSdk is not null && pinnedSdk != sdkVersion) notes.Add($"{globalJson} pins SDK {pinnedSdk}; dotnet selected {sdkVersion}.");
            if (options.Measure && pin is null)
                notes.Add($"No tool manifest pins {InspectCodeNotes.ToolPackage}, so Rider's part ran on the global jb, and another machine can measure otherwise.");

            var verdict = incomplete ? "incomplete" : rows.Any(row => row.Fails) ? "fail" : "pass";
            SortedDictionary<string, int> counts = new(StringComparer.Ordinal);
            foreach (var category in Categories) counts[category] = rows.Count(row => row.Category == category && row.NotJudged is null);
            counts["notJudged"] = rows.Count(row => row.NotJudged is not null);
            return new(target, root, verdict, options.Gate, options.Measure, options.Online, sdkVersion, globalJson, options.Configuration, riderTool, notes, rows)
            {
                Counts = counts,
                Seconds = new(Seconds(clock.GetElapsedTime(started)), Seconds(buildTime), Seconds(copyTime), Seconds(riderTime))
            };
        }
        finally
        {
            foreach (var folder in (string?[])[run, copyTop])
                try { if (folder is not null) Directory.Delete(folder, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        static double Seconds(TimeSpan time) => Math.Round(time.TotalSeconds, 1);
    }

    // The analyzer that reports an IL diagnostic: IL2xxx trimming, IL3000 to IL3049 single-file, other IL3xxx AOT.
    private static string? AnalyzerOf(string id)
    {
        if (!id.StartsWith("IL", StringComparison.Ordinal) || id.Length < 6 || !int.TryParse(id.AsSpan(2), System.Globalization.CultureInfo.InvariantCulture, out var number)) return null;
        return number switch { < 3000 => "trim", < 3050 => "single-file", _ => "AOT" };
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"//\s*ReSharper\s+(?:disable|restore)\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ReSharperComment();

    public static string FormName(string form) => form switch
    {
        SourceSuppressions.Pragma => "#pragma",
        SourceSuppressions.Attribute => "[SuppressMessage]",
        SourceSuppressions.ReSharper => "ReSharper comment",
        ProjectSuppressions.NoWarn => "NoWarn entry",
        ProjectSuppressions.EditorConfig => "lowered rule key",
        _ => "accepted line"
    };

    public static string Plural(int count, string noun, string? plural = null) => $"{count} {(count == 1 ? noun : plural ?? noun + "s")}";

    // The folder of the Git repository that holds root, else root.
    private static string RepositoryTop(string root)
    {
        for (var folder = root; folder is not null; folder = Path.GetDirectoryName(folder))
            if (Directory.Exists(Path.Combine(folder, ".git")) || File.Exists(Path.Combine(folder, ".git"))) return folder;
        return root;
    }

    private sealed record Written(List<Suppression> Source, List<TypeSpan> Types, List<Suppression> NoWarn, List<Suppression> Accepted, List<string> OwnRuleFiles);

    // What the repository writes: its C# files, MSBuild files and rule files in the solution's folder, and the
    // Directory.* files above it up to the top of its repository, from which MSBuild reads them too.
    private static Written Inventory(string root, string top)
    {
        List<Suppression> source = [], noWarn = [], accepted = [];
        List<TypeSpan> types = [];
        List<string> ruleFiles = [];
        foreach (var file in Files(root))
        {
            var name = Path.GetFileName(file);
            var extension = Path.GetExtension(file).ToLowerInvariant();
            if (extension == ".cs")
            {
                var (found, declared) = SourceSuppressions.Read(SolutionFolder.Shown(file, root), File.ReadAllText(file));
                source.AddRange(found);
                types.AddRange(declared);
            }
            else if (extension is ".props" or ".targets" or ".csproj") noWarn.AddRange(ProjectSuppressions.NoWarnEntries(file, root));
            else if (name is ".editorconfig" or ".globalconfig") ruleFiles.Add(file);
            else if (name.Equals(ProjectSuppressions.AcceptedFile, StringComparison.OrdinalIgnoreCase)) accepted.AddRange(ProjectSuppressions.AcceptedLines(file, root));
        }
        if (!string.Equals(top, root, SolutionFolder.PathComparison))
            for (var folder = Path.GetDirectoryName(root); folder is not null && SolutionFolder.IsWithin(folder, top); folder = Path.GetDirectoryName(folder))
                foreach (var name in (string[])["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"])
                    if (File.Exists(Path.Combine(folder, name))) noWarn.AddRange(ProjectSuppressions.NoWarnEntries(Path.Combine(folder, name), root));
        return new(source, types, noWarn, accepted, ruleFiles);
    }

    private static IEnumerable<string> Files(string root)
    {
        Stack<string> pending = new([root]);
        while (pending.TryPop(out var folder))
        {
            foreach (var file in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal)) yield return file;
            foreach (var child in Directory.EnumerateDirectories(folder))
                if (!SkippedFolders.Contains(Path.GetFileName(child)) && (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                    pending.Push(child);
        }
    }

    // What one compilation of the measuring build wrote: the project and target framework, the NoWarn the project
    // set (before the build emptied it), its assets file, the files it compiled and the rule files it read, and the
    // compiler's SARIF log. Paths are full paths in the folder that was built.
    internal sealed record BuildRecord(string Project, string Framework, IReadOnlySet<string> NoWarn, string? Assets,
        IReadOnlyList<string> Compiled, IReadOnlyList<string> RuleFiles, IReadOnlyList<CompilerResult> Results)
    {
        // The compilation ran the trim, the AOT or the single-file analyzer, which report the IL diagnostics.
        public bool TrimAnalysis { get; init; }
        public bool AotAnalysis { get; init; }
        public bool SingleFileAnalysis { get; init; }
    }

    // NoWarnEmptied is false when the build with each NoWarn emptied failed and this one kept them.
    internal sealed record BuildMeasurement(IReadOnlyList<BuildRecord> Records, IReadOnlyList<EngineFinding> Logged, bool NoWarnEmptied = true);

    // The MSBuild file that the build imports after each C# project's own files. It points the compiler's ErrorLog
    // at a file of its own for each compilation, keeps the project's NoWarn and empties it down to the SDK's own IDs,
    // and writes down what the compilation read.
    internal static string MeasuringTargets(string folder) => $"""
        <Project>
          <PropertyGroup>
            <_RefTraceSuppressionsLog>{Escape(folder)}/$([System.Guid]::NewGuid().ToString('N'))</_RefTraceSuppressionsLog>
            <ErrorLog>$(_RefTraceSuppressionsLog).sarif,version=2.1</ErrorLog>
            <_RefTraceNoWarn>$(NoWarn)</_RefTraceNoWarn>
            <NoWarn Condition="'$(RefTraceKeepNoWarn)' != 'true'">CS1701;CS1702;IL2121</NoWarn>
          </PropertyGroup>
          <Target Name="_RefTraceSuppressions" AfterTargets="CoreCompile">
            <WriteLinesToFile File="$(_RefTraceSuppressionsLog).txt" Overwrite="true"
              Lines="project|$(MSBuildProjectFullPath);framework|$(TargetFramework);nowarn|$(_RefTraceNoWarn.Replace(';', ','));assets|$(ProjectAssetsFile);trim|$(EnableTrimAnalyzer);aot|$(EnableAotAnalyzer);singlefile|$(EnableSingleFileAnalyzer);@(Compile->'compile|%(FullPath)');@(EditorConfigFiles->'rule|%(FullPath)');@(GlobalAnalyzerConfigFiles->'rule|%(FullPath)')" />
          </Target>
        </Project>
        """;

    private static string Escape(string path) => path.Replace("%", "%25").Replace(";", "%3B").Replace("$", "%24").Replace("@", "%40").Replace("'", "%27");

    // The measuring build: a full build that leaves warnings warnings, runs the code-style analyzers and imports
    // MeasuringTargets. With artifacts its outputs go to a folder of their own, as in `ref warnings`; without, it
    // builds in place, which is a copy's folder, for jb to read.
    private static async Task<BuildMeasurement> BuildAsync(string target, string root, string folder, bool artifacts, string? configuration,
        Func<string, IReadOnlyList<string>, string, TimeSpan, Task<ProcessResult>> start)
    {
        // The compiler takes `/errorlog:<file>[,version=<v>]` and refused a file whose path has a comma (CS2046, SDK
        // 11.0.101), which a cache folder can have. So the logs go to a folder of their own in the system's
        // temporary folder, which is read and deleted when the build ends.
        var logs = PathSpelling.RealPath(Directory.CreateTempSubdirectory("reftrace-suppressions-").FullName);
        if (logs.IndexOfAny([',', ';']) >= 0)
            throw new InspectionException("invalid-argument", "The temporary folder's path has a comma or a semicolon, which the compiler's ErrorLog does not take; set TMPDIR (TEMP on Windows) to another folder.", logs);
        try
        {
            return await MeasureAsync(target, root, folder, logs, artifacts, configuration, start).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(logs, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<BuildMeasurement> MeasureAsync(string target, string root, string folder, string logs, bool artifacts, string? configuration,
        Func<string, IReadOnlyList<string>, string, TimeSpan, Task<ProcessResult>> start)
    {
        Directory.CreateDirectory(folder);
        var targets = Path.Combine(folder, "suppressions.targets");
        await File.WriteAllTextAsync(targets, MeasuringTargets(logs.Replace('\\', '/'))).ConfigureAwait(false);
        var events = Path.Combine(folder, "build.jsonl");
        List<string> arguments = ["build", target, "--no-incremental", "-nologo", "-v:q", "-clp:NoSummary", "-tl:off",
            "-p:EnforceCodeStyleInBuild=true", "-p:NuGetAudit=false", $"-p:CustomAfterMicrosoftCSharpTargets={PropertyValue(targets)}",
            .. WarningsStayWarnings, WarningsInspector.LoggerSwitch(events)];
        if (artifacts) arguments.Add($"-p:ArtifactsPath={PropertyValue(Directory.CreateDirectory(Path.Combine(folder, "artifacts")).FullName + Path.DirectorySeparatorChar)}");
        if (configuration is not null) arguments.AddRange(["-c", configuration]);
        var built = await start("dotnet", arguments, root, TimeSpan.FromMinutes(30)).ConfigureAwait(false);
        var emptied = true;
        // With NoWarn emptied, an ID that it named and that a rule file sets to error fails the build, which passes
        // with NoWarn: the compiler applies NoWarn before a rule file's severity. Then once more with NoWarn as it is.
        if (built.ExitCode != 0)
        {
            emptied = false;
            foreach (var stale in Directory.EnumerateFiles(logs)) File.Delete(stale);
            if (File.Exists(events)) File.Delete(events);
            built = await start("dotnet", [.. arguments, "-p:RefTraceKeepNoWarn=true"], root, TimeSpan.FromMinutes(30)).ConfigureAwait(false);
        }
        var logged = File.Exists(events) ? BuildEvents.Parse(await File.ReadAllTextAsync(events).ConfigureAwait(false), root) : [];
        if (built.ExitCode != 0)
        {
            var errors = logged.Where(finding => finding.Level == "error").Take(5).Select(finding => $"{finding.Path}:{finding.Line}: {finding.Code} {finding.Message}").ToArray();
            throw new InspectionException("build-failed",
                "dotnet build failed, so what the suppressions hide is not known; `ref warnings` lists its errors:\n"
                + (errors.Length != 0 ? string.Join('\n', errors) : SolutionFolder.LastLines(built.Output + "\n" + built.Error, 15)), target);
        }
        return new(ReadRecords(logs), logged, emptied);

        static string PropertyValue(string text) => text.Replace("%", "%25").Replace(";", "%3B").Replace(",", "%2C");
    }

    private static List<BuildRecord> ReadRecords(string logs)
    {
        List<BuildRecord> records = [];
        foreach (var file in Directory.EnumerateFiles(logs, "*.txt").Order(StringComparer.Ordinal))
        {
            string project = "", framework = "";
            string? assets = null;
            bool trim = false, aot = false, singleFile = false;
            var last = "";
            HashSet<string> noWarn = new(StringComparer.Ordinal);
            List<string> compiled = [], rules = [];
            foreach (var line in File.ReadAllLines(file))
            {
                var bar = line.IndexOf('|', StringComparison.Ordinal);
                // A NoWarn written over several lines keeps its line breaks in the property's value.
                if (bar < 0)
                {
                    if (last == "nowarn") noWarn.UnionWith(NoWarnIds.Normalized(line, project));
                    continue;
                }
                var value = line[(bar + 1)..].Trim();
                last = line[..bar];
                switch (last)
                {
                    case "project": project = value; break;
                    case "framework": framework = value; break;
                    case "nowarn": noWarn.UnionWith(NoWarnIds.Normalized(value, project)); break;
                    case "assets": assets = value.Length == 0 ? null : value; break;
                    case "trim": trim = IsTrue(value); break;
                    case "aot": aot = IsTrue(value); break;
                    case "singlefile": singleFile = IsTrue(value); break;
                    case "compile": compiled.Add(value); break;
                    case "rule": rules.Add(value); break;
                }
            }
            records.Add(new(project, framework, noWarn, assets, compiled, rules, Attribution.Read(Path.ChangeExtension(file, ".sarif")))
            {
                TrimAnalysis = trim, AotAnalysis = aot, SingleFileAnalysis = singleFile
            });
        }
        return records;

        static bool IsTrue(string value) => value.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    // What MSBuild, the SDK and the analyzers read by name from the folders above a solution's.
    private static readonly string[] InheritedFiles =
    [
        "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", ".editorconfig", ".globalconfig", "global.json",
        "NuGet.config", "nuget.config", "NuGet.Config", "dotnet-tools.json", Path.Combine(".config", "dotnet-tools.json")
    ];

    // A copy of the solution's folder in which every ReSharper comment and every lowered rule key is commented
    // out, line for line, so that what they hide is reported at the lines it was hidden at. The files are the ones
    // Git tracks or would track there; outside Git, or where Git ignores the folder, the folder without build
    // output. It lies in the system's temporary folder under short names: Windows starts no process in a working
    // folder whose path is longer than 260 characters, which a copy below the cache folder reached (274 in a test
    // on GitHub's Windows runner, 2026-12-11). Each folder above the solution's that holds a file MSBuild, the SDK
    // or the analyzers read by name gets a folder above the copy, so that the copy's build reads what the
    // solution's reads, and a nearer file still shadows a farther one.
    private static async Task<string> CopyAsync(string root, string copyTop, string run, IReadOnlyList<Suppression> suppressions,
        Func<string, IReadOnlyList<string>, string, TimeSpan, Task<ProcessResult>> start)
    {
        List<string> files = [];
        if (await start("git", ["ls-files", "-z", "--cached", "--others", "--exclude-standard"], root, TimeSpan.FromMinutes(5)).ConfigureAwait(false) is { ExitCode: 0 } listed)
            foreach (var name in listed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var path = Path.GetFullPath(name, root);
                if (Directory.Exists(path)) files.AddRange(Files(path));
                else files.Add(path);
            }
        if (files.Count == 0) files.AddRange(Files(root));
        List<string> ancestors = [];
        for (var folder = Path.GetDirectoryName(root); folder is not null; folder = Path.GetDirectoryName(folder))
            if (InheritedFiles.Any(name => File.Exists(Path.Combine(folder, name)))) ancestors.Add(folder);
        var copyRoot = Path.Combine([copyTop, .. ancestors.Select(_ => "a"), "s"]);
        // The run folder can lie inside the solution's, as the cache of a test does; it is never copied.
        foreach (var file in files.Where(file => File.Exists(file) && !SolutionFolder.IsWithin(file, run)))
            CopyFile(file, Path.Combine(copyRoot, Path.GetRelativePath(root, file)));
        var level = copyRoot;
        foreach (var ancestor in ancestors)
        {
            level = Path.GetDirectoryName(level)!;
            foreach (var name in InheritedFiles.Where(name => File.Exists(Path.Combine(ancestor, name))))
                CopyFile(Path.Combine(ancestor, name), Path.Combine(level, name));
        }
        foreach (var file in suppressions.Where(suppression => suppression.Form is SourceSuppressions.ReSharper or ProjectSuppressions.EditorConfig)
            .GroupBy(suppression => suppression.Path, StringComparer.Ordinal))
            Neutralize(Path.Combine(copyRoot, file.Key), [.. file.Select(suppression => (suppression.Form, suppression.Line))]);
        return copyRoot;

        static void CopyFile(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to, overwrite: true);
        }
    }

    private static void Neutralize(string file, IReadOnlyList<(string Form, int Line)> places)
    {
        if (!File.Exists(file)) return;
        var text = File.ReadAllText(file);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        foreach (var (form, line) in places.Distinct())
        {
            if (line < 1 || line > lines.Length) continue;
            var content = lines[line - 1];
            if (form == ProjectSuppressions.EditorConfig) lines[line - 1] = "# " + content;
            else if (ReSharperComment().Match(content) is { Success: true } comment)
                lines[line - 1] = content[..comment.Index] + "//";
        }
        File.WriteAllText(file, string.Join(newline, lines));
    }

    private static async Task<InspectCodeReport> InspectAsync(string target, string root, string run, string sdkVersion, LocalTool? pin, string? configuration,
        Func<string, IReadOnlyList<string>, string, TimeSpan, Task<ProcessResult>> start, CancellationToken token)
    {
        var sarif = Path.Combine(run, "inspectcode.sarif");
        List<string> arguments = ["inspectcode", target, "--no-build", "--no-updates", "--no-swea", "--severity=WARNING", "--format=Sarif", $"--output={sarif}",
            $"--caches-home={Directory.CreateDirectory(Path.Combine(run, "jb-cache")).FullName}", $"--dotnetcoresdk={sdkVersion}",
            $"--disable-settings-layers={string.Join(';', SolutionFolder.DisabledSettingsLayers)}",
            "--properties=" + string.Join(';', [.. configuration is null ? (string[])[] : ["Configuration=" + configuration],
                .. WarningsStayWarnings.Select(property => property["-p:".Length..])])];
        ProcessResult inspected;
        try
        {
            inspected = pin is not null
                ? await start("dotnet", ["tool", "run", "jb", "--", .. arguments], root, TimeSpan.FromHours(1)).ConfigureAwait(false)
                : await start("jb", arguments, root, TimeSpan.FromHours(1)).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InspectionException("tool-unavailable",
                $"`jb` is not on PATH and no tool manifest pins it. Add it with `dotnet new tool-manifest` and `dotnet tool install {InspectCodeNotes.ToolPackage}`.");
        }
        if (inspected.ExitCode != 0 || !File.Exists(sarif))
            throw new InspectionException("inspection-failed",
                $"jb inspectcode failed in the copy (exit {inspected.ExitCode}):\n{SolutionFolder.LastLines(inspected.Output + "\n" + inspected.Error, 15)}", target);
        return InspectCodeSarif.Parse(await File.ReadAllTextAsync(sarif, token).ConfigureAwait(false), root);
    }

    private static async Task<SuppressionRow> ClassifyAsync(Suppression suppression, Attribution attribution, Facts facts, SuppressionsOptions options,
        IReadOnlyList<string> lostSet, MachineHost host, CancellationToken token)
    {
        var source = suppression.Form is SourceSuppressions.Pragma or SourceSuppressions.Attribute or SourceSuppressions.ReSharper;
        var compiled = !source || facts.Compiled.Contains(suppression.Path);
        // A NoWarn entry counts where a project of the build has its ID in NoWarn: an entry under a Condition that
        // does not hold here, in a project the build does not compile, or in a file only packages' consumers import,
        // hides nothing in this build and can hide something in another one.
        var active = suppression.Form != ProjectSuppressions.NoWarn || facts.Records.Any(record => record.NoWarn.Contains(suppression.Id)
            && (!suppression.InProjectFile || facts.Shown(record.Project) == suppression.Path));
        var notJudged = suppression.Generated ? "generated code" : !compiled ? "no build of the solution compiles this file"
            : !active ? "no project of the build has this ID in NoWarn: a Condition that does not hold here, or a project the build does not compile" : null;
        // The IL diagnostics come from the trim, AOT and single-file analyzers; where no build ran the one that
        // reports an ID, the suppression can serve a publish, here or in a project that trims this assembly.
        var analyzer = AnalyzerOf(suppression.Id);
        var analyzed = analyzer is null || (source ? facts.Analyzed(analyzer, suppression.Path) : facts.Analyzed(analyzer, null));
        var noWarnGap = UnmeasuredNoWarn.FirstOrDefault(gap => suppression.Id.StartsWith(gap.Prefix, StringComparison.Ordinal)).Why;
        var unmeasured = !compiled || !active ? null
            : suppression.Unmeasurable is { } why ? why
            : !analyzed ? $"IL diagnostics that only the {analyzer} analyzer reports, and no build of the file ran it (Enable{analyzer switch { "AOT" => "Aot", "single-file" => "SingleFile", _ => "Trim" }}Analyzer)"
            : suppression.Form switch
            {
                ProjectSuppressions.NoWarn when noWarnGap is not null => noWarnGap,
                ProjectSuppressions.NoWarn when !facts.NoWarnEmptied
                    => "the build with each NoWarn emptied failed, as when a rule file sets one of its IDs to error, and this one kept them",
                SourceSuppressions.Pragma or SourceSuppressions.Attribute or ProjectSuppressions.NoWarn => null,
                ProjectSuppressions.EditorConfig when options.Measure && lostSet.Count != 0
                    => $"the copy's build did not read the shared rule set's {string.Join(", ", lostSet.Select(Path.GetFileName))}, which a path outside the repository names",
                SourceSuppressions.ReSharper or ProjectSuppressions.EditorConfig when !options.Measure => "--measure removes them in a copy and runs the build and Rider there",
                SourceSuppressions.ReSharper or ProjectSuppressions.EditorConfig => null,
                _ => "lines of a step after the build, such as a publish"
            };
        var hidden = compiled && active && unmeasured is null ? attribution.Hidden(suppression) : null;
        // Hiding nothing is no answer where the run cannot see everything the suppression can hide.
        if (hidden is { Count: 0 } && attribution.IsUncertain(suppression))
            (hidden, unmeasured) = (null, "the compiler names a finding with its ID as hidden that no suppression read here covers, so this run cannot tell whether this one hid it");
        else if (hidden is { Count: 0 } && suppression.Conditional)
            (hidden, unmeasured) = (null, "it lies in an #if region, which another configuration or target framework can compile otherwise");
        var found = Annotation.Find(suppression.Annotation);
        var (annotation, problem) = found ?? (null, null);
        // An accepted line names its package and version: it counts again under another one.
        if (annotation is null && problem is null && suppression is { Form: ProjectSuppressions.Accepted, Package: { } package, Version: { } version })
            annotation = new(Annotation.Unavoidable, [new("accepted", $"{package} other than {version}") { Name = package, Version = version }],
                suppression.Annotation ?? "accepted");
        if (found is null && suppression.Annotation is { Length: not 0 } && annotation is null)
            problem = "the reason next to it names no category: start it with `unavoidable until <trigger>:` or `refactor:`";
        List<TriggerCheck>? checks = null;
        if (annotation is { Kind: Annotation.Unavoidable })
        {
            checks = [];
            foreach (var trigger in annotation.Triggers) checks.Add(await CheckAsync(trigger, suppression, facts, options.Online, host, token).ConfigureAwait(false));
        }
        var category = hidden is { Count: 0 } ? Dead
            : annotation is { Kind: Annotation.Refactor } ? Refactor
            : annotation is not null ? checks!.Any(check => check.State == "met") ? Ready : Unavoidable
            : hidden is not null ? Fixable : Unannotated;
        return new(category, suppression.Form, suppression.Path, suppression.Line, suppression.Id, suppression.Text, notJudged is null && Failing.Contains(category))
        {
            NotJudged = notJudged, Unmeasured = unmeasured, Hides = hidden?.Count, Hidden = hidden is { Count: not 0 } ? hidden : null,
            Kind = annotation?.Kind, Reason = annotation?.Reason, Triggers = checks, Problem = problem
        };
    }

    private static async Task<TriggerCheck> CheckAsync(Trigger trigger, Suppression suppression, Facts facts, bool online, MachineHost host, CancellationToken token)
    {
        switch (trigger.Kind)
        {
            case "version":
            {
                var name = trigger.Name!;
                string? current = null;
                if (name.Equals("sdk", StringComparison.OrdinalIgnoreCase)) current = facts.Sdk;
                else if (facts.Tools.FirstOrDefault(candidate => candidate.PackageId.Equals(name, StringComparison.OrdinalIgnoreCase)
                             || candidate.Commands.Contains(name, StringComparer.OrdinalIgnoreCase)) is { } tool) current = tool.Version;
                else if (facts.Packages.TryGetValue(name, out var versions)) current = versions.Min(Comparer<string>.Create(ReleaseCatalog.Compare));
                if (current is null)
                    return new(trigger.Text, trigger.Kind, "met", $"no project resolves {name} and no tool manifest pins it: the dependency is gone, or the name is wrong");
                var order = ReleaseCatalog.Compare(current, trigger.Version!);
                var met = trigger.Operator == ">=" ? order >= 0 : order > 0;
                return new(trigger.Text, trigger.Kind, met ? "met" : "not-met", $"{name} is {current}");
            }
            case "framework":
            {
                var frameworks = facts.FrameworksOf(suppression);
                var met = !frameworks.Contains(trigger.Framework!, StringComparer.OrdinalIgnoreCase);
                return new(trigger.Text, trigger.Kind, met ? "met" : "not-met",
                    frameworks.Count == 0 ? "nothing was built for a target framework" : "built for " + string.Join(", ", frameworks));
            }
            case "accepted":
            {
                if (!facts.Packages.TryGetValue(trigger.Name!, out var versions))
                    return new(trigger.Text, trigger.Kind, "met", $"no project resolves {trigger.Name}");
                var other = versions.Where(version => ReleaseCatalog.Compare(version, trigger.Version!) != 0).ToArray();
                return new(trigger.Text, trigger.Kind, other.Length != 0 ? "met" : "not-met", $"{trigger.Name} is {string.Join(", ", versions)}");
            }
            default:
            {
                if (!online) return new(trigger.Text, trigger.Kind, "unchecked", "checked only with --online");
                var api = IssueTrackers.ApiOf(trigger.Url!);
                if (api is null) return new(trigger.Text, trigger.Kind, "failed", "RefTrace reads GitHub and YouTrack issues only");
                try
                {
                    var closed = IssueTrackers.IsClosed(api, await host.IssueApi(api, token).ConfigureAwait(false));
                    return new(trigger.Text, trigger.Kind, closed ? "met" : "not-met", closed ? "closed" : "open");
                }
                catch (InspectionException error) { return new(trigger.Text, trigger.Kind, "failed", error.Message); }
            }
        }
    }

    // What the triggers are checked against: the SDK, the local tools, the packages that the measuring build
    // resolved, and the target frameworks each file was compiled for.
    private sealed class Facts
    {
        public required string Sdk { get; init; }
        public required IReadOnlyList<LocalTool> Tools { get; init; }
        public required Dictionary<string, SortedSet<string>> Packages { get; init; }
        public required Dictionary<string, SortedSet<string>> FrameworksByFile { get; init; }
        public required SortedSet<string> Frameworks { get; init; }
        public required HashSet<string> Compiled { get; init; }
        public required IReadOnlyList<BuildRecord> Records { get; init; }
        public required string Root { get; init; }
        public required bool NoWarnEmptied { get; init; }

        public string Shown(string project) => SolutionFolder.Shown(project, Root);

        // Whether a build of the file, or of any file for null, ran the analyzer.
        public bool Analyzed(string analyzer, string? path) => Records.Any(record => analyzer switch
        {
            "AOT" => record.AotAnalysis, "single-file" => record.SingleFileAnalysis, _ => record.TrimAnalysis
        } && (path is null || record.Compiled.Any(file => DiagnosticSources.Within(file, Root) == path)));

        public IReadOnlyList<string> FrameworksOf(Suppression suppression)
            => FrameworksByFile.TryGetValue(suppression.Path, out var frameworks) ? [.. frameworks] : [.. Frameworks];

        public static Facts Of(BuildMeasurement measured, string sdk, IReadOnlyList<LocalTool> tools, string root)
        {
            Dictionary<string, SortedSet<string>> packages = new(StringComparer.OrdinalIgnoreCase), byFile = new(StringComparer.Ordinal);
            SortedSet<string> frameworks = new(StringComparer.OrdinalIgnoreCase);
            foreach (var record in measured.Records)
            {
                if (record.Framework.Length != 0) frameworks.Add(record.Framework);
                foreach (var file in record.Compiled)
                    if (DiagnosticSources.Within(file, root) is { } path)
                    {
                        if (!byFile.TryGetValue(path, out var known)) byFile[path] = known = new(StringComparer.OrdinalIgnoreCase);
                        if (record.Framework.Length != 0) known.Add(record.Framework);
                    }
                if (record.Assets is { } assets)
                    foreach (var (id, version) in Restored(assets))
                    {
                        if (!packages.TryGetValue(id, out var versions)) packages[id] = versions = new(StringComparer.OrdinalIgnoreCase);
                        versions.Add(version);
                    }
            }
            return new() { Sdk = sdk, Tools = tools, Packages = packages, FrameworksByFile = byFile, Frameworks = frameworks, Compiled = [.. byFile.Keys],
                Records = measured.Records, Root = root, NoWarnEmptied = measured.NoWarnEmptied };
        }

        // The packages of an assets file, with the version the restore selected.
        private static IEnumerable<(string Id, string Version)> Restored(string assets)
        {
            JsonDocument document;
            try { document = JsonDocument.Parse(File.ReadAllBytes(assets)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { yield break; }
            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("libraries", out var libraries)
                    || libraries.ValueKind != JsonValueKind.Object)
                    yield break;
                foreach (var library in libraries.EnumerateObject())
                {
                    var slash = library.Name.IndexOf('/', StringComparison.Ordinal);
                    if (slash > 0 && SolutionFolder.Text(library.Value, "type") == "package")
                        yield return (library.Name[..slash], library.Name[(slash + 1)..]);
                }
            }
        }
    }
}
