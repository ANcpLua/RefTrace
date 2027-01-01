using System.Text.Json;
using RefTrace.Core;

namespace RefTrace.Build;

public sealed record SuppressionsOptions(string Target, bool Gate = false, bool Measure = false, bool Online = false, string? Configuration = null);

// A warning or an error that a suppression keeps out of the engines' reports. Engine is build or rider.
public sealed record SilencedFinding(string Code, string Path, int Line, string Level, string Message, string Engine);

// A trigger with what the run found: State is met, not-met, unchecked (an issue without --online), missing (the
// tracker knows no such issue) or failed (the tracker gave no answer); Detail says what the tool compared.
public sealed record TriggerCheck(string Text, string Kind, string State, string Detail);

// One suppression and its category: dead (it silences no warning or error), fixable (it silences some and gives no
// reason to stay), unannotated (not measured, and it gives no reason to stay), ready (annotated, and a trigger is
// met), refactor, unavoidable or fixture (annotated and kept). Fails is true for the first four, wherever the suppression is:
// in generated code and in files no build compiles too (fail closed, owner, 2026-12-11). Form unmatched is a finding
// that the compiler names as suppressed by a #pragma or an attribute that RefTrace did not read; it fails as fixable.
public sealed record SuppressionRow(string Category, string Form, string Path, int Line, string Id, string Text, bool Fails)
{
    // It lies in generated code: a regeneration can write it again.
    public bool Generated { get; init; }
    // Warnings and errors it silences; null when the run did not measure it, and Unmeasured says why.
    public int? Silences { get; init; }
    public string? Unmeasured { get; init; }
    public IReadOnlyList<SilencedFinding>? Silenced { get; init; }
    public string? Kind { get; init; }
    public string? Reason { get; init; }
    public IReadOnlyList<TriggerCheck>? Triggers { get; init; }
    // Why the text next to it is no annotation.
    public string? Problem { get; init; }
    // Where what it silences says it belongs (place, file, files or project), and the narrower form to write when it
    // reaches further (SuppressionScope); for a kept or fixable suppression that silences something.
    public string? Scope { get; init; }
    public string? Narrower { get; init; }
    // added, or reason when only its annotation is new or changed, since the merge base with the default branch.
    public string? New { get; init; }
}

// Wall time in seconds, to a tenth: the measuring build, and with --measure the copy's build and Rider.
public sealed record SuppressionsSeconds(double Total, double Build, double Copy, double Rider);

// Verdict is fail when a suppression fails the gate, incomplete when a trigger could not be checked, else pass.
// Base is the branch the suppressions were compared with to find the new ones; BaseProblem says why there is none.
public sealed record SuppressionsReport(string Solution, string Root, string Verdict, bool Gate, bool Measured, bool Online,
    string SdkVersion, string? GlobalJson, string? Configuration, string? RiderTool, IReadOnlyList<string> Notes,
    IReadOnlyList<SuppressionRow> Suppressions)
{
    public string? PinnedSdkVersion { get; init; }
    public SuppressionsBase? Base { get; init; }
    public string? BaseProblem { get; init; }
    public required IReadOnlyDictionary<string, int> Counts { get; init; }
    public required SuppressionsSeconds Seconds { get; init; }
}

// `ref suppressions`: every suppression of a solution, what it silences, and whether it can go. One build measures
// the compiler's suppressions: with an ErrorLog, the C# compiler writes each diagnostic that a `#pragma` or a
// [SuppressMessage] silences into its SARIF log with a `suppressions` entry (SDK 11.0.101, 2026-12-11), and the same
// build, with each project's NoWarn emptied down to the SDK's own IDs, reports what NoWarn silenced. ReSharper comments
// and lowered rule keys need a second build and jb in a copy where they are removed (--measure).
public static partial class SuppressionsInspector
{
    public const string Dead = "dead";
    public const string Fixable = "fixable";
    public const string Unannotated = "unannotated";
    public const string Ready = "ready";
    public const string Refactor = "refactor";
    public const string Unavoidable = "unavoidable";
    public const string Fixture = "fixture";
    public const string Unmatched = "unmatched";
    public static readonly IReadOnlyList<string> Categories = [Dead, Fixable, Unannotated, Ready, Refactor, Unavoidable, Fixture];
    private static readonly HashSet<string> Failing = [with(StringComparer.Ordinal), Dead, Fixable, Unannotated, Ready];

    // What NoWarn silences of these the measuring build cannot show: MSBuild and the SDK raise MSB and NETSDK warnings
    // from MSBuildWarningsAsMessages, which NoWarn filled while the project was evaluated, and NU1900 to NU1904 come
    // from NuGet's audit, which the build switches off so that one commit gets one answer.
    private static readonly (string Prefix, string Why)[] UnmeasuredNoWarn =
    [
        ("MSB", "MSBuild and the SDK raise these IDs before the build can empty NoWarn"),
        ("NETSDK", "MSBuild and the SDK raise these IDs before the build can empty NoWarn"),
        ("NU190", "NuGet's audit IDs, which the measuring build switches off (NuGetAudit=false)")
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
        var (globalJson, pinnedSdk, _) = SolutionFolder.GlobalJson(root);
        var top = SolutionFolder.FindRepositoryRoot(root) ?? root;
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
            var inheritedOwnRuleFiles = inventory.OwnRuleFiles.Select(PathSpelling.RealPath).ToHashSet(SolutionFolder.PathComparer);
            var setFiles = measured.Records.SelectMany(record => record.RuleFiles)
                .Where(file => DiagnosticSources.Within(file, root) is null && !inheritedOwnRuleFiles.Contains(PathSpelling.RealPath(file))
                    && !SolutionFolder.IsWithin(file, run)
                    && !file.EndsWith(".GeneratedMSBuildEditorConfig.editorconfig", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(file) && ProjectSuppressions.IsGlobal(file))
                .Distinct(SolutionFolder.PathComparer).Order(StringComparer.Ordinal).ToArray();
            // The repository's own rule files: the ones in its folders, inherited parent .editorconfig/.globalconfig files up to
            // the repository root, and any rule files in the solution's folder that the build read under another name.
            var ownRuleFiles = inventory.OwnRuleFiles.Concat(measured.Records.SelectMany(record => record.RuleFiles)
                    .Where(file => DiagnosticSources.Within(file, root) is not null && !file.EndsWith(".GeneratedMSBuildEditorConfig.editorconfig", StringComparison.OrdinalIgnoreCase)
                        && File.Exists(file)))
                .Select(PathSpelling.RealPath).Distinct(SolutionFolder.PathComparer).Order(StringComparer.Ordinal).ToArray();
            Dictionary<string, string> defaults = new(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, level) in measured.Records.SelectMany(record => record.Rules)) defaults.TryAdd(id, level);
            var lowered = ProjectSuppressions.Lowered(ownRuleFiles, setFiles, root, defaults)
                .Where(key => key.GlobalConfig || !key.Path.StartsWith("../", StringComparison.Ordinal)
                    || inventory.SourceFiles.Any(file => ProjectSuppressions.AppliesTo(key, file, root)))
                .ToArray();
            List<Suppression> all = [.. inventory.Source, .. inventory.NoWarn, .. lowered, .. inventory.Accepted];
            Attribution attribution = new(all, inventory.Types);
            attribution.FromBuild(measured, root);

            string? riderTool = null;
            string[] lostSet = [];
            IReadOnlySet<Suppression> untouched = new HashSet<Suppression>();
            string? copyFailed = null;
            TimeSpan copyTime = TimeSpan.Zero, riderTime = TimeSpan.Zero;
            if (options.Measure)
            {
                var copyFrom = clock.GetTimestamp();
                copyTop = PathSpelling.RealPath(Directory.CreateTempSubdirectory("reftrace-copy-").FullName);
                (var copyRoot, untouched, var copiedAncestors) = await CopyAsync(root, top, copyTop, run, all, Start).ConfigureAwait(false);
                var copyTarget = Path.Combine(copyRoot, Path.GetFileName(target));
                BuildMeasurement? copied = null;
                // The repository's build can fail with the suppressions commented out, as one that checks a generated
                // rule file against its source does (ANcpLua.Analyzers, 2026-12-11): then they are not measured.
                try { copied = await BuildAsync(copyTarget, copyRoot, Path.Combine(run, "copy-build"), artifacts: false, options.Configuration, Start).ConfigureAwait(false); }
                catch (InspectionException error) when (error.Code == "build-failed")
                {
                    copyFailed = "the copy's build failed with them commented out: " + error.Message.Split('\n').Skip(1).FirstOrDefault(line => line.Length != 0);
                }
                copyTime = clock.GetElapsedTime(copyFrom);
                if (copied is not null)
                {
                    // The shared rule set reaches the build from outside the repository, usually from a package. One that
                    // a path outside the copied files names is missing in the copy, whose rules are then not the set.
                    var copySet = copied.Records.SelectMany(record => record.RuleFiles).Select(PathSpelling.RealPath).ToHashSet(SolutionFolder.PathComparer);
                    // The two builds may differ in this only where a set file lies outside both of them.
                    lostSet = [.. setFiles.Where(file =>
                    {
                        var real = PathSpelling.RealPath(file);
                        return !copySet.Contains(real)
                            && !(copiedAncestors.TryGetValue(real, out var mirrored) && copySet.Contains(mirrored));
                    })];
                    if (lostSet.Length == 0) attribution.FromCopy(copied, copyRoot, root);
                    var riderFrom = clock.GetTimestamp();
                    var report = await InspectAsync(copyTarget, copyRoot, copyTop, sdkVersion, pin, options.Configuration, Start, cancellationToken).ConfigureAwait(false);
                    riderTime = clock.GetElapsedTime(riderFrom);
                    riderTool = report.ToolName;
                    attribution.FromRider(report.Findings, root);
                }
            }

            var facts = Facts.Of(measured, sdkVersion, tools, root, inventory.Conditions, inventory.Types);
            var compared = await SuppressionBaseline.CompareAsync(root, all, Start).ConfigureAwait(false);
            List<SuppressionRow> rows = [];
            var incomplete = false;
            foreach (var suppression in all.OrderBy(item => item.Path, StringComparer.Ordinal).ThenBy(item => item.Line).ThenBy(item => item.Id, StringComparer.Ordinal))
            {
                var row = await ClassifyAsync(suppression, attribution, facts, options, lostSet, untouched, copyFailed, host, cancellationToken).ConfigureAwait(false);
                incomplete |= row.Triggers?.Any(trigger => trigger.State == "failed") == true;
                rows.Add(row with { New = compared.New.GetValueOrDefault(suppression) });
            }
            // A finding that the compiler names as suppressed by what RefTrace did not read fails as a row of its own, at
            // the finding's place: the suppression is somewhere, and gives no reason anyone can read here.
            foreach (var (finding, form) in attribution.Unmatched.OrderBy(item => item.Finding.Path, StringComparer.Ordinal).ThenBy(item => item.Finding.Line))
                rows.Add(new(Fixable, Unmatched, finding.Path, finding.Line, finding.Code, $"suppressed by a {form} that RefTrace did not read", Fails: true)
                {
                    Silences = 1, Silenced = [finding],
                    Problem = $"the compiler names {finding.Code} here as suppressed by a {form}, and no suppression RefTrace read covers it: find it, then fix the warning or annotate it"
                });

            List<string> notes = [];
            if (attribution.Suppressed.Count != 0)
                notes.Add($"{Plural(attribution.Suppressed.Count, "warning")} silenced by analyzer packages' DiagnosticSuppressors "
                    + $"({string.Join(", ", attribution.Suppressed.Select(item => item.Suppressor).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))}), "
                    + "which no file of the repository writes: they do not fail.");
            foreach (var group in rows.Where(row => row.Unmeasured is not null).GroupBy(row => row.Unmeasured!, StringComparer.Ordinal))
                notes.Add($"Not measured: {string.Join(", ", group.GroupBy(row => row.Form).Select(form => Plural(form.Count(), FormName(form.Key))))}; {group.Key}.");
            var uncheckedIssues = rows.Sum(row => row.Triggers?.Count(trigger => trigger.State == "unchecked") ?? 0);
            if (uncheckedIssues != 0)
                notes.Add($"{Plural(uncheckedIssues, "issue or pull request")} in annotations not checked: --online asks GitHub or YouTrack whether each exists and is closed.");
            if (options.Measure && pin is null)
                notes.Add($"No tool manifest pins {InspectCodeNotes.ToolPackage}, so Rider's part ran on the global jb, and another machine can measure otherwise.");

            var verdict = incomplete ? "incomplete" : rows.Any(row => row.Fails) ? "fail" : "pass";
            SortedDictionary<string, int> counts = new(StringComparer.Ordinal);
            foreach (var category in Categories) counts[category] = rows.Count(row => row.Category == category);
            counts["new"] = rows.Count(row => row.New is not null);
            return new(target, root, verdict, options.Gate, options.Measure, options.Online, sdkVersion, globalJson, options.Configuration, riderTool, notes, rows)
            {
                PinnedSdkVersion = pinnedSdk,
                Base = compared.Base, BaseProblem = compared.Problem, Counts = counts,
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
        if (!id.StartsWith("IL", StringComparison.Ordinal) || id.Length < 6
            || !int.TryParse(id.AsSpan(2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
            return null;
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
        ProjectSuppressions.MsBuild => "MSBuild suppression",
        ProjectSuppressions.EditorConfig => "lowered rule key",
        Unmatched => "unread suppression",
        _ => "accepted line"
    };

    public static string Plural(int count, string noun, string? plural = null) => $"{count} {(count == 1 ? noun : plural ?? noun + "s")}";

    // Conditions: each C# file's lines of #if, #elif, #else and #endif.
    private sealed record Written(List<Suppression> Source, List<TypeSpan> Types, List<Suppression> NoWarn, List<Suppression> Accepted, List<string> OwnRuleFiles,
        Dictionary<string, IReadOnlyList<int>> Conditions, List<string> SourceFiles);

    // What the repository writes: its C# files, MSBuild files and rule files in the solution's folder, and the
    // Directory.* and inherited rule files above it up to the top of its repository, from which MSBuild and Roslyn read them too.
    private static Written Inventory(string root, string top)
    {
        List<Suppression> source = [], noWarn = [], accepted = [];
        List<TypeSpan> types = [];
        List<string> ruleFiles = [], sourceFiles = [];
        Dictionary<string, IReadOnlyList<int>> conditions = new(StringComparer.Ordinal);
        var files = Files(root).ToArray();
        // `global using X = ...SuppressMessage;` in one file names the attribute in all of them.
        Dictionary<string, string> texts = new(StringComparer.Ordinal);
        foreach (var file in files.Where(file => Path.GetExtension(file).Equals(".cs", StringComparison.OrdinalIgnoreCase))) texts[file] = File.ReadAllText(file);
        HashSet<string> aliases = [.. texts.Values.SelectMany(text => SourceSuppressions.Aliases(text, global: true))];
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var extension = Path.GetExtension(file).ToLowerInvariant();
            if (extension == ".cs")
            {
                var shown = SolutionFolder.Shown(file, root);
                sourceFiles.Add(shown);
                var (found, declared, lines) = SourceSuppressions.ReadAll(shown, texts[file], aliases);
                source.AddRange(found);
                types.AddRange(declared);
                if (lines.Count != 0) conditions[shown] = lines;
            }
            else if (extension is ".props" or ".targets" or ".csproj" or ".fsproj" or ".vbproj") noWarn.AddRange(ProjectSuppressions.NoWarnEntries(file, root));
            else if (name.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase) || extension == ".globalconfig") ruleFiles.Add(file);
            else if (name.Equals(ProjectSuppressions.AcceptedFile, StringComparison.OrdinalIgnoreCase)) accepted.AddRange(ProjectSuppressions.AcceptedLines(file, root));
        }
        if (!string.Equals(top, root, SolutionFolder.PathComparison))
        {
            var stoppedEditorConfig = HasRootTrue(Path.Combine(root, ".editorconfig"));
            for (var folder = Path.GetDirectoryName(root); folder is not null && SolutionFolder.IsWithin(folder, top); folder = Path.GetDirectoryName(folder))
            {
                foreach (var name in (string[])["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"])
                    if (File.Exists(Path.Combine(folder, name))) noWarn.AddRange(ProjectSuppressions.NoWarnEntries(Path.Combine(folder, name), root));
                var parentEditorConfig = Path.Combine(folder, ".editorconfig");
                if (!stoppedEditorConfig && File.Exists(parentEditorConfig))
                {
                    ruleFiles.Add(parentEditorConfig);
                    stoppedEditorConfig = HasRootTrue(parentEditorConfig);
                }
                var parentGlobalConfig = Path.Combine(folder, ".globalconfig");
                if (File.Exists(parentGlobalConfig)) ruleFiles.Add(parentGlobalConfig);
            }
        }
        return new(source, types, noWarn, accepted, ruleFiles, conditions, sourceFiles);
    }

    private static bool HasRootTrue(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] is '#' or ';') continue;
                if (line[0] == '[') return false;
                var equals = line.IndexOf('=', StringComparison.Ordinal);
                if (equals > 0 && line[..equals].Trim().Equals("root", StringComparison.OrdinalIgnoreCase))
                    return line[(equals + 1)..].Split(['#', ';'])[0].Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private static IEnumerable<string> Files(string root)
    {
        Stack<string> pending = new([root]);
        while (pending.TryPop(out var folder))
        {
            foreach (var file in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal)) yield return file;
            foreach (var child in Directory.EnumerateDirectories(folder))
                if (!SolutionFolder.SkippedDirectories.Contains(Path.GetFileName(child)) && (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                    pending.Push(child);
        }
    }

    // What one compilation of the measuring build wrote: the project and target framework, the NoWarn the project
    // set (before the build emptied it), its assets file, the files it compiled and the rule files it read, and the
    // compiler's SARIF log. Paths are full paths in the folder that was built.
    internal sealed record BuildRecord(string Project, string Framework, IReadOnlySet<string> NoWarn, string? Assets,
        IReadOnlyList<string> Compiled, IReadOnlyList<string> RuleFiles, IReadOnlyList<CompilerResult> Results)
    {
        // The IDs of the analyzers that ran in the compilation, with each one's default level.
        public IReadOnlyDictionary<string, string> Rules { get; init; } = new Dictionary<string, string>();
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

    private static string Escape(string path) => path
        .Replace("%", "%25").Replace(";", "%3B").Replace("$", "%24").Replace("@", "%40").Replace("'", "%27")
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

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
            "-p:EnforceCodeStyleInBuild=true", "-p:NuGetAudit=false", $"-p:CustomAfterMicrosoftCSharpTargets={SolutionFolder.EscapeMsBuildProperty(targets)}",
            .. SolutionFolder.WarningsStayWarningsArgs, WarningsInspector.LoggerSwitch(events)];
        if (artifacts) arguments.Add($"-p:ArtifactsPath={SolutionFolder.EscapeMsBuildProperty(Directory.CreateDirectory(Path.Combine(folder, "artifacts")).FullName + Path.DirectorySeparatorChar)}");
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
                "dotnet build failed, so what the suppressions silence is not known; `ref warnings` lists its errors:\n"
                + (errors.Length != 0 ? string.Join('\n', errors) : SolutionFolder.LastLines(built.Output + "\n" + built.Error, 15)), target);
        }
        return new(ReadRecords(logs), logged, emptied);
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
            var (results, analyzed) = Attribution.Read(Path.ChangeExtension(file, ".sarif"));
            records.Add(new(project, framework, noWarn, assets, compiled, rules, results)
            {
                TrimAnalysis = trim, AotAnalysis = aot, SingleFileAnalysis = singleFile, Rules = analyzed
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
    // out, line for line, so that what they silence is reported at the lines it was silenced at. The files are the ones
    // Git tracks or would track there; outside Git, or where Git ignores the folder, the folder without build
    // output. It lies in the system's temporary folder under short names: Windows starts no process in a working
    // folder whose path is longer than 260 characters, which a copy below the cache folder reached (274 in a test
    // on GitHub's Windows runner, 2026-12-11). Each folder above the solution's that holds a file MSBuild, the SDK
    // or the analyzers read by name gets a folder above the copy, so that the copy's build reads what the
    // solution's reads, and a nearer file still shadows a farther one.
    // Returns the copy's solution folder and the suppressions it could not comment out without changing another byte.
    private static async Task<(string Root, IReadOnlySet<Suppression> Untouched, Dictionary<string, string> CopiedAncestors)> CopyAsync(string root, string top, string copyTop, string run, IReadOnlyList<Suppression> suppressions,
        Func<string, IReadOnlyList<string>, string, TimeSpan, Task<ProcessResult>> start)
    {
        List<string> files = [];
        ProcessResult? listed;
        try { listed = await start("git", ["ls-files", "-z", "--cached", "--others", "--exclude-standard"], root, TimeSpan.FromMinutes(5)).ConfigureAwait(false); }
        catch (System.ComponentModel.Win32Exception) { listed = null; }
        if (listed is { ExitCode: 0 })
            foreach (var name in listed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var path = Path.GetFullPath(name, root);
                if (Directory.Exists(path)) files.AddRange(Files(path));
                else files.Add(path);
            }
        if (files.Count == 0) files.AddRange(Files(root));
        // Ancestors inside the repository keep their real folder names relative to top so anchored .editorconfig
        // sections such as [src/Lib/*.cs] still match inside the copy; folders outside the repository stay short ("a").
        List<string> outsideAncestors = [];
        List<string> repoAncestors = [];
        for (var folder = Path.GetDirectoryName(root); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (SolutionFolder.IsWithin(folder, top)) repoAncestors.Add(folder);
            else if (InheritedFiles.Any(name => File.Exists(Path.Combine(folder, name)))) outsideAncestors.Add(folder);
        }
        var copyRepoTop = Path.Combine([copyTop, .. outsideAncestors.Select(_ => "a"), "s"]);
        var copyRoot = repoAncestors.Count == 0 ? copyRepoTop : Path.Combine(copyRepoTop, Path.GetRelativePath(top, root));
        // The run folder can lie inside the solution's, as the cache of a test does; it is never copied.
        foreach (var file in files.Where(file => File.Exists(file) && !SolutionFolder.IsWithin(file, run)))
            CopyFile(file, Path.Combine(copyRoot, Path.GetRelativePath(root, file)));
        Dictionary<string, string> copiedAncestors = new(SolutionFolder.PathComparer);
        foreach (var ancestor in repoAncestors)
        {
            var destDir = string.Equals(ancestor, top, SolutionFolder.PathComparison)
                ? copyRepoTop : Path.Combine(copyRepoTop, Path.GetRelativePath(top, ancestor));
            foreach (var name in InheritedFiles.Where(name => File.Exists(Path.Combine(ancestor, name))))
            {
                var sourcePath = Path.Combine(ancestor, name);
                var destinationPath = Path.Combine(destDir, name);
                CopyFile(sourcePath, destinationPath);
                copiedAncestors[PathSpelling.RealPath(sourcePath)] = PathSpelling.RealPath(destinationPath);
            }
        }
        var level = copyRepoTop;
        foreach (var ancestor in outsideAncestors)
        {
            level = Path.GetDirectoryName(level)!;
            foreach (var name in InheritedFiles.Where(name => File.Exists(Path.Combine(ancestor, name))))
            {
                var sourcePath = Path.Combine(ancestor, name);
                var destinationPath = Path.Combine(level, name);
                CopyFile(sourcePath, destinationPath);
                copiedAncestors[PathSpelling.RealPath(sourcePath)] = PathSpelling.RealPath(destinationPath);
            }
        }
        HashSet<Suppression> untouched = [];
        // A key RefTrace cannot attribute stays: commenting it out would change the copy's findings for nothing.
        foreach (var file in suppressions.Where(suppression => suppression.Form is SourceSuppressions.ReSharper
                         || (suppression.Form == ProjectSuppressions.EditorConfig && suppression.Unmeasurable is null))
                     .GroupBy(suppression => suppression.Path, StringComparer.Ordinal))
        {
            var original = PathSpelling.RealPath(Path.GetFullPath(file.Key, root));
            var targetPath = copiedAncestors.TryGetValue(original, out var mirrored) ? mirrored : Path.Combine(copyRoot, file.Key);
            untouched.UnionWith(Neutralize(targetPath, [.. file]));
        }
        return (copyRoot, untouched, copiedAncestors);

        // A file that cannot be copied leaves no answer, not a copy that builds otherwise than the solution.
        static void CopyFile(string from, string to)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(from, to, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new InspectionException("inspection-failed", $"--measure could not copy {from}: {error.Message}", from);
            }
        }
    }

    // Comments out ReSharper comments and rule keys in a copied file, and changes no other byte. The file is decoded as
    // the inventory read it (File.ReadAllText: a byte-order mark, else UTF-8) and written back only when that decoding
    // gives its bytes back exactly, so a file in another encoding, or with bytes UTF-8 does not take, stays as it is. A
    // ReSharper comment is replaced where the lexer found it, never text in a string on the same line, and a rule
    // key's line gets `# ` in front; line breaks stay as they were. Returns the suppressions it left in place.
    private static IReadOnlyList<Suppression> Neutralize(string file, IReadOnlyList<Suppression> places)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(file); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return places; }
        string text;
        System.Text.Encoding encoding;
        using (var reader = new StreamReader(new MemoryStream(bytes), new System.Text.UTF8Encoding(false), detectEncodingFromByteOrderMarks: true))
        {
            text = reader.ReadToEnd();
            encoding = reader.CurrentEncoding;
        }
        var preamble = encoding.GetPreamble();
        byte[] mark = preamble.Length != 0 && bytes.AsSpan().StartsWith(preamble) ? preamble : [];
        if (!bytes.AsSpan().SequenceEqual([.. mark, .. encoding.GetBytes(text)])) return places;

        List<(int Start, int End, string With)> edits = [];
        List<Suppression> left = [];
        var lineStarts = LineStarts(text);
        CSharpText? source = null;
        foreach (var place in places.DistinctBy(place => (place.Form, place.Line)))
        {
            if (place.Line < 1 || place.Line > lineStarts.Count)
            {
                left.Add(place);
                continue;
            }
            if (place.Form == ProjectSuppressions.EditorConfig)
            {
                edits.Add((lineStarts[place.Line - 1], lineStarts[place.Line - 1], "# "));
                continue;
            }
            source ??= new CSharpText(text);
            var comment = source.Comments.FirstOrDefault(candidate => candidate.Line == place.Line && candidate.Text.StartsWith("//", StringComparison.Ordinal)
                && ReSharperComment().IsMatch(candidate.Text));
            if (comment.Text is null) left.Add(place);
            else edits.Add((comment.Start, comment.End, "//"));
        }
        // The other suppressions of a line share its edit.
        left.AddRange(places.Where(place => !left.Contains(place) && left.Any(other => other.Line == place.Line && other.Form == place.Form)));
        if (edits.Count == 0) return left;
        System.Text.StringBuilder edited = new(text);
        foreach (var (start, end, with) in edits.Distinct().OrderByDescending(edit => edit.Start)) edited.Remove(start, end - start).Insert(start, with);
        try { File.WriteAllBytes(file, [.. mark, .. encoding.GetBytes(edited.ToString())]); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return places; }
        return left;
    }

    // Where each line starts: after \n, \r\n or a lone \r, as CSharpText and File.ReadAllLines count lines.
    private static List<int> LineStarts(string text)
    {
        List<int> starts = [0];
        for (var index = 0; index < text.Length; index++)
            if (text[index] == '\n' || (text[index] == '\r' && (index + 1 == text.Length || text[index + 1] != '\n')))
                starts.Add(index + 1);
        return starts;
    }

    private static async Task<InspectCodeReport> InspectAsync(string target, string root, string run, string sdkVersion, LocalTool? pin, string? configuration,
        Func<string, IReadOnlyList<string>, string, TimeSpan, Task<ProcessResult>> start, CancellationToken token)
    {
        var sarif = Path.Combine(run, "inspectcode.sarif");
        List<string> arguments = ["inspectcode", target, "--no-build", "--no-updates", "--no-swea", "--severity=WARNING", "--format=Sarif", $"--output={sarif}",
            $"--caches-home={Directory.CreateDirectory(Path.Combine(run, "jb-cache")).FullName}", $"--dotnetcoresdk={sdkVersion}",
            $"--disable-settings-layers={string.Join(';', SolutionFolder.DisabledSettingsLayers)}",
            "--properties=" + string.Join(';', [.. configuration is null ? (string[])[] : ["Configuration=" + configuration],
                .. SolutionFolder.WarningsStayWarningsProperties])];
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
        IReadOnlyList<string> lostSet, IReadOnlySet<Suppression> untouched, string? copyFailed, MachineHost host, CancellationToken token)
    {
        var source = suppression.Form is SourceSuppressions.Pragma or SourceSuppressions.Attribute or SourceSuppressions.ReSharper;
        var compiled = !source || facts.Compiled.Contains(suppression.Path);
        // A NoWarn entry counts where a project of the build has its ID in NoWarn: an entry under a Condition that
        // does not hold here, in a project the build does not compile, or in a file only packages' consumers import,
        // silences nothing in this build and can silence something in another one.
        var active = suppression.Form != ProjectSuppressions.NoWarn || facts.Records.Any(record => record.NoWarn.Contains(suppression.Id)
            && (!suppression.InProjectFile || facts.Shown(record.Project) == suppression.Path));

        // The IL diagnostics come from the trim, AOT and single-file analyzers; where no build ran the one that
        // reports an ID, the suppression can serve a publish, here or in a project that trims this assembly.
        var analyzer = AnalyzerOf(suppression.Id);
        var analyzed = analyzer is null || (source ? facts.Analyzed(analyzer, suppression.Path) : facts.Analyzed(analyzer, null));
        var noWarnGap = UnmeasuredNoWarn.FirstOrDefault(gap => suppression.Id.StartsWith(gap.Prefix, StringComparison.Ordinal)).Why;
        // What the run did not execute is not measured, never dead: a file no build compiles, a NoWarn whose Condition
        // does not hold, an analyzer, a step or an #if branch that did not run (owner, 2026-12-11).
        var unmeasured = !compiled ? "no build of the solution compiles this file"
            : !active ? "no project of the build has this ID in NoWarn: a Condition that does not hold here, or a project the build does not compile"
            : suppression.Unmeasurable is { } why ? why
            : untouched.Contains(suppression) ? "--measure could not comment it out in the copy without changing other bytes of the file, such as in a file that is not UTF-8"
            : copyFailed is not null && suppression.Form is SourceSuppressions.ReSharper or ProjectSuppressions.EditorConfig ? copyFailed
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
        var silenced = unmeasured is null ? attribution.Silenced(suppression) : null;
        // Silencing nothing is no answer where the run cannot see everything the suppression can silence.
        if (silenced is { Count: 0 } && attribution.IsUncertain(suppression))
            (silenced, unmeasured) = (null, "the compiler names a finding with its ID as suppressed that no suppression read here covers, so this run cannot tell whether this one silenced it");
        else if (silenced is { Count: 0 } && !facts.Ran(suppression))
            (silenced, unmeasured) = (null, $"no analyzer of this build reports {suppression.Id}: its rules are off, no project references it, or a later step such as a publish raises it");
        else if (silenced is { Count: 0 } && facts.ReachesConditional(suppression))
            (silenced, unmeasured) = (null, "it reaches #if code, which another configuration or target framework can compile otherwise");
        var found = Annotation.Find(suppression.Annotation);
        var (annotation, problem) = found ?? (null, null);
        // An accepted line names its package and version: it counts again under another one.
        if (annotation is null && problem is null && suppression is { Form: ProjectSuppressions.Accepted, Package: { } package, Version: { } version })
            annotation = new(Annotation.Unavoidable, [new("accepted", $"{package} other than {version}") { Name = package, Version = version }],
                suppression.Annotation ?? "accepted");
        if (found is null && suppression.Annotation is { Length: not 0 } && annotation is null)
            problem = "the text next to it starts with none of `unavoidable until`, `refactor until` and `fixture:`";
        List<TriggerCheck>? checks = null;
        if (annotation is not null)
        {
            checks = [];
            foreach (var trigger in annotation.Triggers) checks.Add(await CheckAsync(trigger, suppression, facts, options.Online, host, token).ConfigureAwait(false));
            // An issue the tracker does not know is no reason to stay: the annotation counts as none.
            if (checks.FirstOrDefault(check => check.State == "missing") is { } missing)
                (annotation, checks, problem) = (null, null, $"{missing.Text} names no issue or pull request: {missing.Detail}");
        }
        var category = silenced is { Count: 0 } ? Dead
            : annotation is not null && checks!.Any(check => check.State == "met") ? Ready
            : annotation is { Kind: Annotation.Refactor } ? Refactor
            : annotation is { Kind: Annotation.Fixture } ? Fixture
            : annotation is not null ? Unavoidable
            : silenced is not null ? Fixable : Unannotated;
        var (scope, narrower) = silenced is { Count: not 0 } && category is Fixable or Refactor or Unavoidable or Fixture ? SuppressionScope.Of(suppression, silenced) : (null, null);
        return new(category, suppression.Form, suppression.Path, suppression.Line, suppression.Id, suppression.Text, Failing.Contains(category))
        {
            Generated = suppression.Generated, Unmeasured = unmeasured, Silences = silenced?.Count, Silenced = silenced is { Count: not 0 } ? silenced : null,
            Kind = annotation?.Kind, Reason = annotation?.Reason, Triggers = checks, Problem = problem, Scope = scope, Narrower = narrower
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
                // The version that the projects the suppression belongs to resolve, the lowest of them: a trigger is met
                // only when each of its builds has moved past the version.
                else if (facts.PackagesOf(suppression).TryGetValue(name, out var versions)) current = versions.Min(Comparer<string>.Create(ReleaseCatalog.Compare));
                if (current is null)
                    return new(trigger.Text, trigger.Kind, "met",
                        $"no project that the suppression belongs to resolves {name}, and no tool manifest pins it: the dependency is gone, or the name is wrong");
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
                // One request for each issue: GitHub answers 60 an hour without a token.
                if (!facts.Issues.TryGetValue(api.AbsoluteUri, out var answer))
                {
                    try
                    {
                        var closed = IssueTrackers.IsClosed(api, await host.IssueApi(api, token).ConfigureAwait(false));
                        answer = (closed ? "met" : "not-met", closed ? "closed" : "open");
                    }
                    catch (InspectionException error) when (error.Code == IssueTrackers.NotFound) { answer = ("missing", error.Message); }
                    catch (InspectionException error) { answer = ("failed", error.Message); }
                    facts.Issues[api.AbsoluteUri] = answer;
                }
                return new(trigger.Text, trigger.Kind, answer.State, answer.Detail);
            }
        }
    }

    // What the triggers are checked against: the SDK, the local tools, the packages that each project of the
    // measuring build resolved, and the target frameworks each file was compiled for.
    private sealed class Facts
    {
        public required string Sdk { get; init; }
        public required IReadOnlyList<LocalTool> Tools { get; init; }
        public required Dictionary<string, SortedSet<string>> Packages { get; init; }
        public required Dictionary<string, Dictionary<string, SortedSet<string>>> PackagesByAssets { get; init; }
        public required Dictionary<string, List<BuildRecord>> RecordsByFile { get; init; }
        public required Dictionary<string, SortedSet<string>> FrameworksByFile { get; init; }
        public required SortedSet<string> Frameworks { get; init; }
        public required HashSet<string> Compiled { get; init; }
        public required IReadOnlyList<BuildRecord> Records { get; init; }
        public required string Root { get; init; }
        public required bool NoWarnEmptied { get; init; }
        public required IReadOnlyDictionary<string, IReadOnlyList<int>> Conditions { get; init; }
        public required ILookup<string, TypeSpan> TypesByName { get; init; }
        // What the trackers answered in this run, by API address.
        public Dictionary<string, (string State, string Detail)> Issues { get; } = new(StringComparer.Ordinal);

        public string Shown(string project) => SolutionFolder.Shown(project, Root);

        // Whether a build of the file, or of any file for null, ran the analyzer.
        public bool Analyzed(string analyzer, string? path) => Records.Any(record => analyzer switch
        {
            "AOT" => record.AotAnalysis, "single-file" => record.SingleFileAnalysis, _ => record.TrimAnalysis
        } && (path is null || record.Compiled.Any(file => DiagnosticSources.Within(file, Root) == path)));

        public IReadOnlyList<string> FrameworksOf(Suppression suppression)
            => FrameworksByFile.TryGetValue(suppression.Path, out var frameworks) ? [.. frameworks] : [.. Frameworks];

        // The compilations a suppression belongs to: the ones of its file, of the project whose file holds its NoWarn,
        // else all of the build; null for all.
        private IEnumerable<BuildRecord>? RecordsOf(Suppression suppression) => suppression.Form switch
        {
            SourceSuppressions.Pragma or SourceSuppressions.ReSharper => RecordsByFile.GetValueOrDefault(suppression.Path),
            SourceSuppressions.Attribute when !suppression.AssemblyLevel || suppression.Target is not null => RecordsByFile.GetValueOrDefault(suppression.Path),
            ProjectSuppressions.NoWarn or ProjectSuppressions.MsBuild when suppression.InProjectFile => Records.Where(record => Shown(record.Project) == suppression.Path),
            _ => null
        };

        // Whether an engine that reports the ID ran for the suppression: the compiler for its own CS IDs and for a
        // suppression of all IDs, Rider for its inspections (with --measure), else an analyzer whose rules a
        // compilation of the suppression's projects listed.
        public bool Ran(Suppression suppression)
        {
            var id = suppression.Id;
            if (suppression.Form == SourceSuppressions.ReSharper || id is "*" or "All" || id.StartsWith("CS", StringComparison.OrdinalIgnoreCase)
                || (suppression.Form == ProjectSuppressions.EditorConfig && suppression.Text.StartsWith("resharper_", StringComparison.OrdinalIgnoreCase)))
                return true;
            return (RecordsOf(suppression) ?? Records).Any(record => record.Rules.ContainsKey(id));
        }

        // Whether the suppression reaches code between #if and #endif: a #pragma's or ReSharper region's lines, an
        // attribute's declaration and the other parts of its type, else any file its compilations compiled.
        public bool ReachesConditional(Suppression suppression)
        {
            if (suppression.Conditional) return true;
            bool Within(string path, int from, int to) => Conditions.TryGetValue(path, out var lines) && lines.Any(line => line > from && line <= to);
            switch (suppression.Form)
            {
                case SourceSuppressions.Pragma or SourceSuppressions.ReSharper:
                    return Within(suppression.Path, suppression.Line, suppression.EndLine);
                case SourceSuppressions.Attribute when !suppression.AssemblyLevel:
                    return Within(suppression.Path, suppression.Line, suppression.EndLine)
                        || (suppression.TypeName is { } type && TypesByName[type].Any(span => Within(span.Path, span.Start - 1, span.End)));
                default:
                    var records = RecordsOf(suppression) ?? Records;
                    return records.SelectMany(record => record.Compiled).Select(file => DiagnosticSources.Within(file, Root)).Any(path => path is not null && Conditions.ContainsKey(path));
            }
        }

        // The packages of the projects a suppression belongs to: the ones that compile its file, the project whose
        // file holds its NoWarn, else every project of the build.
        public Dictionary<string, SortedSet<string>> PackagesOf(Suppression suppression)
        {
            var records = RecordsOf(suppression);
            if (records is null) return Packages;
            Dictionary<string, SortedSet<string>> packages = new(StringComparer.OrdinalIgnoreCase);
            foreach (var record in records)
                if (record.Assets is { } assets && PackagesByAssets.TryGetValue(assets, out var resolved))
                    foreach (var (id, versions) in resolved)
                    {
                        if (!packages.TryGetValue(id, out var known)) packages[id] = known = new(StringComparer.OrdinalIgnoreCase);
                        known.UnionWith(versions);
                    }
            return packages;
        }

        public static Facts Of(BuildMeasurement measured, string sdk, IReadOnlyList<LocalTool> tools, string root,
            IReadOnlyDictionary<string, IReadOnlyList<int>> conditions, IReadOnlyList<TypeSpan> types)
        {
            Dictionary<string, SortedSet<string>> packages = new(StringComparer.OrdinalIgnoreCase), byFile = new(StringComparer.Ordinal);
            Dictionary<string, Dictionary<string, SortedSet<string>>> byAssets = new(SolutionFolder.PathComparer);
            Dictionary<string, List<BuildRecord>> recordsByFile = new(StringComparer.Ordinal);
            SortedSet<string> frameworks = new(StringComparer.OrdinalIgnoreCase);
            foreach (var record in measured.Records)
            {
                if (record.Framework.Length != 0) frameworks.Add(record.Framework);
                foreach (var file in record.Compiled)
                    if (DiagnosticSources.Within(file, root) is { } path)
                    {
                        if (!byFile.TryGetValue(path, out var known)) byFile[path] = known = new(StringComparer.OrdinalIgnoreCase);
                        if (record.Framework.Length != 0) known.Add(record.Framework);
                        if (!recordsByFile.TryGetValue(path, out var compiling)) recordsByFile[path] = compiling = [];
                        compiling.Add(record);
                    }
                if (record.Assets is { } assets && !byAssets.ContainsKey(assets))
                {
                    Dictionary<string, SortedSet<string>> resolved = new(StringComparer.OrdinalIgnoreCase);
                    foreach (var (id, version) in Restored(assets))
                    {
                        if (!resolved.TryGetValue(id, out var own)) resolved[id] = own = new(StringComparer.OrdinalIgnoreCase);
                        own.Add(version);
                        if (!packages.TryGetValue(id, out var versions)) packages[id] = versions = new(StringComparer.OrdinalIgnoreCase);
                        versions.Add(version);
                    }
                    byAssets[assets] = resolved;
                }
            }
            return new() { Sdk = sdk, Tools = tools, Packages = packages, PackagesByAssets = byAssets, RecordsByFile = recordsByFile, FrameworksByFile = byFile,
                Frameworks = frameworks, Compiled = [.. byFile.Keys], Records = measured.Records, Root = root, NoWarnEmptied = measured.NoWarnEmptied,
                Conditions = conditions, TypesByName = types.ToLookup(type => type.Name, StringComparer.Ordinal) };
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
