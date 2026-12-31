using System.Collections.Concurrent;
using System.Text.Json;
using RefTrace.Build;
using RefTrace.Cli;

namespace RefTrace.Tests;

// `ref warnings` with both engines replaced: what it asks of dotnet and jb, what it prints and how it exits.
[TestClass]
public sealed class WarningsCommandTests(TestContext context)
{
    private const string Unused = "warning CS0168: The variable 'x' is declared but never used";

    // A solution folder on disk, and the answers of dotnet and jb.
    private sealed class Engines
    {
        public Engines(TestContext context)
        {
            // The command reports paths below the folder as the disk spells it.
            Root = PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "warnings-" + Guid.NewGuid().ToString("N"))).FullName);
            Cache = Path.Combine(Root, ".cache");
            Write("App.slnx", "<Solution />");
            // Without it the command would find the global.json of the repository these tests run in.
            Write("global.json", """{ "sdk": { "version": "11.0.101" } }""");
            Write("src/App/App.csproj", "<Project />");
            Write("src/App/A.cs", "");
            Write("src/App/Sub/B.cs", "");
            Write("src/Lib/Lib.csproj", "<Project />");
            Write("src/Lib/C.cs", "");
            Manifest = Path.Combine(Root, "dotnet-tools.json");
        }

        public string Root { get; }
        public string Cache { get; }
        public string? Manifest { get; set; }
        public string Sdk { get; init; } = "11.0.101";
        // What RefTrace's logger writes for the rebuild of one target: a line of JSON per warning or error.
        public Func<string, string> BuildOutput { get; set; } = _ => "";
        // What the rebuild prints, which is read only when it fails without a diagnostic.
        public string BuildConsole { get; set; } = "";
        // A rebuild into which MSBuild did not load the logger.
        public bool LoggerMissing { get; set; }
        public int BuildExit { get; set; }
        public string? Sarif { get; set; } = WarningsParityTests.Sarif();
        public int RestoreExit { get; set; }
        public string RestoreOutput { get; set; } = "";
        public int BuildInPlaceExit { get; set; }
        // A solution that treats warnings as errors and has one: its own restore and build in place fail, and
        // the same commands succeed once they leave warnings as warnings.
        public bool StopsAtAWarning { get; set; }
        // The one project file whose build stops that way; null for the restore and every build.
        public string? StopsOnlyIn { get; set; }
        // The projects, relative to the folder, that the build in place starts for a target; nothing is written
        // when it is null, as when MSBuild did not load RefTrace's logger.
        public Func<string, IEnumerable<string>>? Started { get; set; }
        // Project files, by name, whose build in place fails also with warnings left as warnings.
        public HashSet<string> InPlaceFailsFor { get; } = new(StringComparer.Ordinal);
        public int CleanExit { get; set; }
        public int InspectExit { get; set; }
        // A jb that answers from its cache folder, as the real one does; null for the report in Sarif.
        public Func<string, string>? InspectFromCache { get; set; }
        // Rule files that MSBuild names for each project beyond the ones in the solution's folder.
        public List<string> RuleFilesOfPackages { get; } = [];
        // The NoWarn that MSBuild evaluates for a project file, by its name, or by `name|framework` for one of
        // the target frameworks that TargetFrameworks gives it; the SDK's own for the others.
        public Dictionary<string, string> NoWarn { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> TargetFrameworks { get; } = new(StringComparer.Ordinal);
        // MSBuild's whole answer for a project file, by its name, in place of the one made up here.
        public Dictionary<string, string> Evaluations { get; } = new(StringComparer.Ordinal);
        // The clock stands still unless an engine takes its seconds, so every run prints the same times.
        private StoppedClock Clock { get; } = new();
        public TimeProvider? Time { get; init; }
        public double RestoreSeconds { get; set; }
        public double BuildInPlaceSeconds { get; set; }
        public double BuildSeconds { get; set; }
        public double InspectSeconds { get; set; }
        public string InspectOutput { get; set; } = "";
        public bool JbMissing { get; set; }
        public TimeSpan? CacheLockTimeout { get; set; }
        public Func<CancellationToken, Task>? BeforeRebuild { get; set; }
        public TextWriter? Progress { get; set; }
        public ConcurrentQueue<ProcessRequest> Requests { get; } = [];
        public ConcurrentQueue<string> ArtifactFolders { get; } = [];

        public string Write(string name, string text)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        public MachineHost Host => new() { Run = RunAsync, CacheDirectory = Cache, RiderApps = [], CurrentDirectory = Root, Time = Time ?? Clock, CacheLockTimeout = CacheLockTimeout, Progress = Progress };

        // The command's own rebuild, which goes to a folder of its own; a build in place has no such folder.
        public static bool IsRebuild(ProcessRequest request) => request.Arguments[0] == "build" && request.Arguments.Contains("--no-incremental");
        public static bool IsBuildInPlace(ProcessRequest request) => request.Arguments[0] == "build" && !request.Arguments.Contains("--no-incremental");
        public static bool IsInspection(ProcessRequest request) => request.Arguments.Contains("inspectcode");
        public static bool IsRestore(ProcessRequest request) => request.Arguments[0] == "restore";
        public static bool IsClean(ProcessRequest request) => request.Arguments[0] == "clean";
        // The properties that leave a warning a warning, as dotnet takes them.
        public static readonly string[] WithWarnings =
        [
            "-p:TreatWarningsAsErrors=false", "-p:WarningsAsErrors=", "-p:CodeAnalysisTreatWarningsAsErrors=false",
            "-p:MSBuildTreatWarningsAsErrors=false", "-p:MSBuildWarningsAsErrors="
        ];
        public static bool LeavesWarnings(ProcessRequest request) => WithWarnings.All(request.Arguments.Contains);
        public ProcessRequest Build => Requests.Single(IsRebuild);
        public ProcessRequest Inspect => Requests.Single(IsInspection);
        public ProcessRequest Restore => Requests.Single(IsRestore);
        public static string CacheHome(ProcessRequest inspection)
            => inspection.Arguments.Single(argument => argument.StartsWith("--caches-home=", StringComparison.Ordinal))["--caches-home=".Length..];

        private static void WriteLog(string path, string lines) => File.WriteAllText(path, lines);

        // -logger:<class>,"<assembly>";"<file>": MSBuild loads the class from the assembly and hands it the file.
        // Both paths are quoted, since MSBuild splits the switch at commas and semicolons.
        private static string LoggerFile(IReadOnlyList<string> arguments)
        {
            var logger = arguments.Single(argument => argument.StartsWith("-logger:", StringComparison.Ordinal))["-logger:".Length..].Split("\";\"");
            Assert.HasCount(2, logger);
            Assert.StartsWith("RefTrace.BuildLogger.DiagnosticLogger,\"", logger[0]);
            Assert.EndsWith("\"", logger[1]);
            Assert.IsTrue(File.Exists(logger[0][(logger[0].IndexOf('"') + 1)..]), "the logger's assembly lies beside the tool's");
            return logger[1][..^1];
        }

        private async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests.Enqueue(request);
            var arguments = request.Arguments;
            if (request.Executable == "dotnet" && arguments is ["--version"])
                return new(Sdk.Length == 0 ? 1 : 0, Sdk, Sdk.Length == 0 ? "A compatible .NET SDK was not found." : "");
            if (request.Executable == "dotnet" && arguments is ["tool", "list", ..])
                return new(0, JsonSerializer.Serialize(new
                {
                    version = 1,
                    data = Manifest is null ? [] : new[] { new { packageId = "jetbrains.resharper.globaltools", version = "2026.3.2", commands = new[] { "jb" }, manifest = Manifest } }
                }), "");
            // What fails only where a warning counts as an error succeeds with the properties.
            var stops = StopsAtAWarning && (StopsOnlyIn is null || Path.GetFileName(arguments[1]) == StopsOnlyIn);
            var stopped = stops && !LeavesWarnings(request) ? 1 : 0;
            if (request.Executable == "dotnet" && arguments[0] == "restore")
            {
                Clock.Advance(RestoreSeconds);
                return new(RestoreExit != 0 ? RestoreExit : stopped, stopped != 0 ? "error NU1510: PackageReference X will not be pruned." : RestoreOutput, "");
            }
            if (request.Executable == "dotnet" && arguments[0] == "clean")
            {
                Assert.IsFalse(arguments.Any(argument => argument.StartsWith("-p:", StringComparison.Ordinal)), "the clean removes what the repository's own build writes");
                return new(CleanExit, CleanExit == 0 ? "" : "error MSB3231: Unable to remove directory", "");
            }
            if (request.Executable == "dotnet" && arguments[0] == "msbuild")
            {
                CollectionAssert.IsSubsetOf(new[] { "-getProperty:NoWarn", "-getItem:EditorConfigFiles" }, arguments.ToArray());
                var project = Path.GetFileName(arguments[1]);
                var framework = arguments.SingleOrDefault(argument => argument.StartsWith("-p:TargetFramework=", StringComparison.Ordinal))?["-p:TargetFramework=".Length..];
                var several = TargetFrameworks.GetValueOrDefault(project, "");
                return new(0, Evaluations.TryGetValue(project, out var recorded) ? recorded : JsonSerializer.Serialize(new
                {
                    Properties = new
                    {
                        ProjectAssetsFile = "", TargetFramework = framework ?? (several.Length == 0 ? "net11.0" : ""), TargetFrameworks = several,
                        NoWarn = NoWarn.GetValueOrDefault($"{project}|{framework}", NoWarn.GetValueOrDefault(project, "1701;1702"))
                    },
                    Items = new { EditorConfigFiles = RuleFilesOfPackages.Select(path => new { Identity = path, FullPath = path }), GlobalAnalyzerConfigFiles = Array.Empty<string>() }
                }), "");
            }
            if (IsBuildInPlace(request))
            {
                Clock.Advance(BuildInPlaceSeconds);
                Assert.IsFalse(arguments.Any(argument => argument.StartsWith("-p:ArtifactsPath=", StringComparison.Ordinal)), "a build in place goes to the solution's own folders");
                // Only the builds in place of the solution's targets carry the logger, not one for jb's sake.
                if (Started is not null && arguments.Any(argument => argument.StartsWith("-logger:", StringComparison.Ordinal)))
                    await File.AppendAllLinesAsync(LoggerFile(arguments), Started(arguments[1]).Select(project => JsonSerializer.Serialize(new { started = Path.Combine(Root, project) })), token);
                // A warning that counts as an error is printed either way: as an error by the solution's own build,
                // else as a warning. A build that breaks prints the same both times, an ordinary warning included.
                var printed = (BuildInPlaceExit != 0 ? "C.cs(2,9): warning CS0169: The field 'f' is never used\nerror MSB4018: the build in place broke\n" : "")
                    + (stops ? $"A.cs(5,9): {(stopped != 0 ? "error" : "warning")} CS0168: The variable 'x' is declared but never used\n" : "");
                if (InPlaceFailsFor.Contains(Path.GetFileName(arguments[1]))) return new(1, "error NETSDK1100: To build a project targeting Windows on this operating system, set the EnableWindowsTargeting property to true.", "");
                return new(BuildInPlaceExit != 0 ? BuildInPlaceExit : stopped, printed, "");
            }
            if (request.Executable == "dotnet" && arguments[0] == "build")
            {
                if (BeforeRebuild is not null) await BeforeRebuild(token);
                var artifacts = arguments.Single(argument => argument.StartsWith("-p:ArtifactsPath=", StringComparison.Ordinal))["-p:ArtifactsPath=".Length..];
                ArtifactFolders.Enqueue(artifacts);
                Assert.IsTrue(Directory.Exists(artifacts), "the build's own folder exists while it runs");
                // Written before this call returns, as every answer of the build and the restore is: then the clock
                // moves for the engine that is asked and for no other.
                if (!LoggerMissing) WriteLog(LoggerFile(arguments), BuildOutput(arguments[1]));
                Clock.Advance(BuildSeconds);
                return new(BuildExit, BuildConsole, "");
            }
            Assert.IsTrue(arguments.Contains("inspectcode"), string.Join(' ', arguments));
            if (JbMissing) throw new System.ComponentModel.Win32Exception(2, "No such file or directory");
            var output = arguments.Single(argument => argument.StartsWith("--output=", StringComparison.Ordinal))["--output=".Length..];
            Clock.Advance(InspectSeconds);
            if (InspectFromCache is not null) await File.WriteAllTextAsync(output, InspectFromCache(CacheHome(request)), token);
            else if (Sarif is not null) await File.WriteAllTextAsync(output, Sarif, token);
            return new(InspectExit, InspectOutput, "");
        }
    }

    private async Task<(int Exit, string Output, string Error)> RunAsync(Engines engines, params string[] arguments)
    {
        await using var output = new StringWriter();
        await using var error = new StringWriter();
        var exit = await CliApplication.RunAsync(["warnings", .. arguments], output, error, packageSource: null, context.CancellationToken, engines.Host);
        return (exit, output.ToString(), error.ToString());
    }

    // One line of the logger for a diagnostic written as the console shows it: `warning CS0168: text`.
    private static string Located(Engines engines, string file, int line, string diagnostic, string project = "src/App/App.csproj")
    {
        var parts = diagnostic.Split(' ', 3);
        return WarningsParityTests.Raised(parts[0], parts[1].TrimEnd(':'), Path.Combine(engines.Root, file), line, parts[2], Path.Combine(engines.Root, project)) + "\n";
    }

    // A clock that moves only when a test moves it.
    private sealed class StoppedClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(double seconds) => Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
    }

    [TestMethod]
    public async Task NoFindings_PassWithExitZeroAndNameTheVersionsAndSettings()
    {
        var engines = new Engines(context);
        var result = await RunAsync(engines);

        Assert.AreEqual(0, result.Exit);
        Assert.AreEqual("", result.Error);
        Assert.Contains($"ref warnings  {Path.GetFileName(engines.Root)}/App.slnx", result.Output);
        Assert.Contains("dotnet build       0 errors, 0 warnings  (SDK 11.0.101, pinned by global.json, build succeeded, 0.0 s)", result.Output);
        Assert.Contains("Rider inspections  0 errors, 0 warnings  (JetBrains Inspect Code 2026.3.2, jb 2026.3.2 pinned in dotnet-tools.json, 0.0 s)", result.Output);
        // Nothing is hidden by NoWarn beyond the SDK's own entries, so the header has no line about it.
        Assert.DoesNotContain("NoWarn", result.Output);
        Assert.Contains("off: GlobalAll, GlobalPerProduct, SolutionPersonal, ProjectPersonal", result.Output);
        Assert.EndsWith("\nPASS  no warnings or errors\n", result.Output);
        Assert.AreEqual((await RunAsync(engines, "--plain")).Output, result.Output);
    }

    [TestMethod]
    public async Task Engines_RunPinnedOfflineAndWithoutPersonalSettings()
    {
        var engines = new Engines(context);
        await RunAsync(engines, "-c", "Release");

        var target = Path.Combine(engines.Root, "App.slnx");
        var build = engines.Build;
        CollectionAssert.AreEqual(new[] { "build", target, "--no-incremental" }, build.Arguments.Take(3).ToArray());
        CollectionAssert.IsSubsetOf(new[] { "-p:EnforceCodeStyleInBuild=true", "-p:NuGetAudit=false", "-tl:off", "-c", "Release" }, build.Arguments.ToArray());
        // A warning stays a warning, also where the solution asks for an error, so the build reaches every project.
        CollectionAssert.IsSubsetOf(Engines.WithWarnings, build.Arguments.ToArray());
        Assert.AreEqual(engines.Root, build.Directory);
        Assert.AreEqual("en", build.Environment["DOTNET_CLI_UI_LANGUAGE"]);
        // A null value removes what the process would inherit: no roll-forward policy of a caller reaches an engine.
        Assert.IsTrue(build.Environment.TryGetValue("DOTNET_ROLL_FORWARD", out var rollForward) && rollForward is null);
        Assert.IsTrue(engines.Inspect.Environment.TryGetValue("DOTNET_ROLL_FORWARD", out rollForward) && rollForward is null);

        var inspect = engines.Inspect;
        // The jb of the tool manifest, not whatever the machine has installed.
        Assert.AreEqual("dotnet", inspect.Executable);
        CollectionAssert.AreEqual(new[] { "tool", "run", "jb", "--", "inspectcode", target }, inspect.Arguments.Take(6).ToArray());
        CollectionAssert.IsSubsetOf(new[]
        {
            "--no-build", "--no-updates", "--no-swea", "--severity=WARNING", "--format=Sarif", "--dotnetcoresdk=11.0.101",
            "--disable-settings-layers=GlobalAll;GlobalPerProduct;SolutionPersonal;ProjectPersonal",
            // Rider judges with the same properties as the build.
            "--properties=Configuration=Release;TreatWarningsAsErrors=false;WarningsAsErrors=;CodeAnalysisTreatWarningsAsErrors=false;MSBuildTreatWarningsAsErrors=false;MSBuildWarningsAsErrors="
        }, inspect.Arguments.ToArray());
        // A cache folder per jb version and solution.
        Assert.StartsWith(Path.Combine(engines.Cache, "inspectcode", "2026.3.2", "App-"), Engines.CacheHome(inspect));
        Assert.IsFalse(inspect.Arguments.Any(argument => argument.StartsWith("--include", StringComparison.Ordinal)));

        var debug = new Engines(context);
        await RunAsync(debug);
        Assert.Contains("--properties=TreatWarningsAsErrors=false;WarningsAsErrors=;CodeAnalysisTreatWarningsAsErrors=false;MSBuildTreatWarningsAsErrors=false;MSBuildWarningsAsErrors=",
            debug.Inspect.Arguments.ToArray());
    }

    [TestMethod]
    public async Task ProjectsOnlyOneEngineJudges_AreNamedAndJbSkipsWhatTheSolutionDoesNotBuild()
    {
        // The solution lists Demo but does not build it, and its build compiles Docs, which it does not list.
        Engines Solution(string slnx)
        {
            var engines = new Engines(context);
            engines.Write("App.slnx", slnx);
            engines.Write("samples/Demo/Demo.csproj", "<Project />");
            engines.Write("src/Tools.csproj", "<Project />");
            engines.Write("tools/Docs/Docs.csproj", "<Project />");
            engines.NoWarn["Demo.csproj"] = "1701;1702;CS1591";
            engines.Started = _ => ["src/App/App.csproj", "src/Lib/Lib.csproj", "tools/Docs/Docs.csproj"];
            return engines;
        }
        const string listed = """<Solution><Project Path="src/App/App.csproj" /><Project Path="src/Lib/Lib.csproj" /><Project Path="samples/Demo/Demo.csproj"><Build Project="false" /></Project></Solution>""";
        var engines = Solution(listed);
        var result = await RunAsync(engines, "--gate");

        Assert.AreEqual(0, result.Exit);
        Assert.Contains("\n  Rider never inspects tools/Docs/Docs.csproj: the build compiles it, but the solution does not list it, so jb reads it only as an "
            + "assembly and its findings come from the build alone. List it in the solution, or run `ref warnings` on it.\n", result.Output);
        Assert.Contains("\n  Neither engine judged samples/Demo/Demo.csproj: the solution's build skips it, because its configuration does not build it, "
            + "so jb skipped it as well. Run `ref warnings` on the project to judge it.\n", result.Output);
        Assert.Contains("--exclude=samples/Demo/**", engines.Inspect.Arguments.ToArray());
        // CS1591 is hidden only in the project that neither engine judged, so nothing is hidden from them.
        Assert.DoesNotContain("NoWarn", result.Output);
        // Without a configuration the solution's build compiles Docs in the one jb reads: one build in place.
        Assert.HasCount(1, engines.Requests.Where(Engines.IsBuildInPlace));

        // With --files the build compiles the projects of the named files, which says nothing about what the
        // solution builds: nothing is skipped.
        var scoped = Solution(listed);
        var named = await RunAsync(scoped, "--files", "src/App/A.cs");
        Assert.DoesNotContain("Neither engine judged", named.Output);
        Assert.IsFalse(scoped.Inspect.Arguments.Any(argument => argument.StartsWith("--exclude", StringComparison.Ordinal)));

        // A project whose folder holds, or lies in, the folder of a project jb inspects cannot be left out by its
        // folder, since the SDK compiles every file below a project's folder: jb inspects it, and the note says
        // that Rider alone judged it, so a compiler error there is not taken for a jb defect.
        engines.Write("samples/Host.csproj", "<Project />");
        foreach (var slnx in new[]
                 {
                     """<Solution><Project Path="src/App/App.csproj" /><Project Path="src/Tools.csproj"><Build Project="false" /></Project></Solution>""",
                     """<Solution><Project Path="src/App/App.csproj" /><Project Path="samples/Host.csproj" /><Project Path="samples/Demo/Demo.csproj"><Build Project="false" /></Project></Solution>"""
                 })
        {
            var nested = Solution(slnx);
            nested.Write("samples/Host.csproj", "<Project />");
            nested.Started = _ => ["src/App/App.csproj", "samples/Host.csproj"];
            nested.Sarif = WarningsParityTests.Sarif((".CSharpErrors", "error", "src/App/A.cs", 2, "Cannot convert expression type 'string' to return type 'int'"));
            var holding = await RunAsync(nested);
            Assert.DoesNotContain("Neither engine judged", holding.Output);
            Assert.IsFalse(nested.Inspect.Arguments.Any(argument => argument.StartsWith("--exclude", StringComparison.Ordinal)));
            var project = slnx.Contains("Tools", StringComparison.Ordinal) ? "src/Tools.csproj" : "samples/Demo/Demo.csproj";
            Assert.Contains($"  Rider alone judged {project}: the solution's build skips it, and jb could not leave it out", holding.Output);
            Assert.Contains("Rider reports 1 compiler error where the build, which succeeded, reports none. What a note here names can explain it", holding.Output);
            Assert.DoesNotContain("jb most likely misreads code the compiler accepts at", holding.Output);
        }

        // A build in place that failed may not have started every project it would have: nothing is left out then.
        var failing = Solution(listed);
        failing.BuildInPlaceExit = 1;
        failing.BuildExit = 1;
        failing.BuildOutput = _ => Located(failing, "src/App/A.cs", 3, "error CS0103: The name 'y' does not exist in the current context");
        await RunAsync(failing);
        Assert.IsFalse(failing.Inspect.Arguments.Any(argument => argument.StartsWith("--exclude", StringComparison.Ordinal)));

        // A project file that a build starts and deletes, such as WPF's temporary one, is no project to name.
        var temporary = Solution(listed);
        temporary.Started = _ => ["src/App/App.csproj", "src/Lib/Lib.csproj", "src/App/App_k2x4w0_wpftmp.csproj"];
        Assert.DoesNotContain("wpftmp", (await RunAsync(temporary)).Output);
    }

    [TestMethod]
    public async Task Configuration_ReachesTheOutputsJbReadsForProjectsItsSolutionDoesNotHold()
    {
        // A project run alone: jb reads the outputs of its references in the configuration of its environment,
        // which is the one the build of the project compiles them in.
        var alone = new Engines(context);
        await RunAsync(alone, "src/App/App.csproj", "-c", "Release");
        Assert.AreEqual("Release", alone.Inspect.Environment["Configuration"]);
        Assert.IsFalse(alone.Build.Environment.ContainsKey("Configuration"));
        var debug = new Engines(context);
        await RunAsync(debug, "src/App/App.csproj");
        Assert.IsFalse(debug.Inspect.Environment.ContainsKey("Configuration"));

        // A solution's build compiles a project that it does not list in that project's own default configuration,
        // and jb reads it in the selected one: the command builds it in place in that one, too.
        var solution = new Engines(context);
        solution.Write("App.slnx", """<Solution><Project Path="src/App/App.csproj" /></Solution>""");
        solution.Started = _ => ["src/App/App.csproj", "src/Lib/Lib.csproj"];
        await RunAsync(solution, "-c", "Release");
        Assert.IsFalse(solution.Inspect.Environment.ContainsKey("Configuration"));
        var inPlace = solution.Requests.Where(Engines.IsBuildInPlace).ToArray();
        CollectionAssert.AreEqual(new[] { Path.Combine(solution.Root, "App.slnx"), Path.Combine(solution.Root, "src", "Lib", "Lib.csproj") },
            inPlace.Select(request => request.Arguments[1]).ToArray());
        CollectionAssert.IsSubsetOf(new[] { "-c", "Release" }, inPlace[1].Arguments.ToArray());

        // On its own such a project can fail where it builds as a reference, for a Windows target framework on
        // macOS, for one. That costs jb its outputs, which a note says, and it is no failed build of the solution.
        var alone2 = new Engines(context);
        alone2.Write("App.slnx", """<Solution><Project Path="src/App/App.csproj" /></Solution>""");
        alone2.Started = _ => ["src/App/App.csproj", "src/Lib/Lib.csproj"];
        alone2.InPlaceFailsFor.Add("Lib.csproj");
        alone2.Sarif = WarningsParityTests.Sarif((".CSharpErrors", "error", "src/App/A.cs", 4, "Cannot resolve symbol 'Lib'"));
        var unbuilt = await RunAsync(alone2, "-c", "Release");
        Assert.AreEqual(1, unbuilt.Exit, unbuilt.Output);
        Assert.Contains("jb reads src/Lib/Lib.csproj in Release, which the solution's build does not compile, and `dotnet build -c Release` of it failed here", unbuilt.Output);
        Assert.Contains("What a note here names can explain it: code that no build compiled, or outputs jb could not read", unbuilt.Output);
        Assert.DoesNotContain("The solution's own `dotnet build` failed", unbuilt.Output);
        Assert.IsFalse(alone2.Requests.Any(Engines.IsClean));
    }

    [TestMethod]
    public async Task Solution_IsRestoredAndBuiltInPlaceBeforeEitherEngineStarts()
    {
        // Rider reads packages, source generators and generated code from the solution's own bin and obj, and a
        // build can read them too; a fresh clone has none. With them in place its first run gives the second one's result.
        var engines = new Engines(context);
        Assert.AreEqual(0, (await RunAsync(engines, "-c", "Release")).Exit);

        var target = Path.Combine(engines.Root, "App.slnx");
        var restore = engines.Restore;
        CollectionAssert.AreEqual(new[] { "restore", target }, restore.Arguments.Take(2).ToArray());
        CollectionAssert.IsSubsetOf(new[] { "-p:NuGetAudit=false", "-p:Configuration=Release" }, restore.Arguments.ToArray());
        Assert.AreEqual(engines.Root, restore.Directory);
        // An ordinary incremental build, with nothing that the repository's own `dotnet build` would not pass.
        var inPlace = engines.Requests.Single(Engines.IsBuildInPlace);
        CollectionAssert.AreEqual(new[] { "build", target, "--no-restore" }, inPlace.Arguments.Take(3).ToArray());
        CollectionAssert.IsSubsetOf(new[] { "-c", "Release" }, inPlace.Arguments.ToArray());
        Assert.IsFalse(inPlace.Arguments.Any(argument => argument.StartsWith("-p:", StringComparison.Ordinal)));
        var order = engines.Requests.ToList();
        Assert.IsLessThan(order.IndexOf(inPlace), order.IndexOf(restore));
        Assert.IsLessThan(order.IndexOf(engines.Build), order.IndexOf(inPlace));
        Assert.IsLessThan(order.IndexOf(engines.Inspect), order.IndexOf(inPlace));
        // Both succeeded, so nothing ran twice, and the outputs stay: they are the repository's own.
        Assert.IsFalse(order.Any(Engines.IsClean));

        // With --files the whole solution is restored, because Rider loads all of it, and only the projects of the
        // named files are built: a project that another agent is editing elsewhere does not stand in the way.
        var scoped = new Engines(context);
        await RunAsync(scoped, "--files", "src/App/A.cs");
        Assert.AreEqual(target.Replace(engines.Root, scoped.Root), scoped.Restore.Arguments[1]);
        Assert.AreEqual(Path.Combine(scoped.Root, "src", "App", "App.csproj"), scoped.Requests.Single(Engines.IsBuildInPlace).Arguments[1]);
    }

    [TestMethod]
    public async Task ARestoreOrABuildInPlaceThatFails_IsNoResultUnlessTheRebuildSaysWhy()
    {
        // A restore that fails leaves both engines without their inputs: no result, and neither starts.
        var offline = new Engines(context) { RestoreExit = 1, RestoreOutput = "error NU1301: Unable to load the service index for source https://api.nuget.org/v3/index.json." };
        var failed = await RunAsync(offline);
        Assert.AreEqual(2, failed.Exit);
        Assert.AreEqual("", failed.Output);
        Assert.Contains("error [restore-failed]", failed.Error);
        Assert.Contains("NU1301", failed.Error);
        Assert.IsFalse(offline.Requests.Any(request => request.Arguments[0] == "build" || Engines.IsInspection(request)));
        // It was tried once more with warnings left as warnings, in case one of them was the error.
        CollectionAssert.AreEqual(new[] { false, true }, offline.Requests.Where(Engines.IsRestore).Select(Engines.LeavesWarnings).ToArray());

        // The build in place fails although the command's own rebuild compiles everything: Rider's inputs can be missing.
        var broken = new Engines(context) { BuildInPlaceExit = 1 };
        var inconsistent = await RunAsync(broken);
        Assert.AreEqual(2, inconsistent.Exit);
        Assert.AreEqual("", inconsistent.Output);
        Assert.Contains("error [build-failed]", inconsistent.Error);
        Assert.Contains("the build in place broke", inconsistent.Error);
        Assert.Contains("also with warnings left as warnings", inconsistent.Error);
        // It was tried a second time. That build printed no warning that the solution's own build had not printed
        // as a warning, so it compiled nothing that build refuses, and its outputs stay.
        CollectionAssert.AreEqual(new[] { false, true }, broken.Requests.Where(Engines.IsBuildInPlace).Select(Engines.LeavesWarnings).ToArray());
        Assert.IsFalse(broken.Requests.Any(Engines.IsClean));

        // Code that does not compile fails both builds: the rebuild's errors are the answer. What Rider cannot
        // resolve beyond them is named with its likely cause.
        var uncompiled = new Engines(context)
        {
            BuildExit = 1, BuildInPlaceExit = 1,
            Sarif = WarningsParityTests.Sarif((".CSharpErrors", "error", "src/App/A.cs", 4, "Cannot resolve symbol 'Generated'"))
        };
        uncompiled.BuildOutput = _ => Located(uncompiled, "src/Lib/C.cs", 3, "error IDE0051: Private member 'C.M' is unused", "src/Lib/Lib.csproj");
        var listed = await RunAsync(uncompiled);
        Assert.AreEqual(1, listed.Exit);
        Assert.Contains("error    IDE0051 (1)", listed.Output);
        Assert.Contains("Rider can't resolve 1 name where the build reports no error. The build failed", listed.Output);
        Assert.DoesNotContain("dotnet clean", listed.Output);
        Assert.IsFalse(uncompiled.Requests.Any(Engines.IsClean));

        // After a build without an error, a name only Rider cannot resolve is most likely jb's defect, and it still counts.
        var differs = new Engines(context) { Sarif = uncompiled.Sarif };
        var kept = await RunAsync(differs);
        Assert.AreEqual(1, kept.Exit);
        Assert.Contains("Rider reports 1 compiler error where the build, which succeeded, reports none: jb most likely misreads code the compiler accepts", kept.Output);
        Assert.Contains("src/App/A.cs:4  Rider only", kept.Output);
        Assert.AreEqual(1, differs.Requests.Count(Engines.IsInspection));
    }

    [TestMethod]
    public async Task AWarningTheSolutionTreatsAsAnError_IsListedAsAWarningWithTheOnesBehindIt()
    {
        // The solution's own build stops at the first project with a warning that counts as an error, here Lib,
        // and never compiles App, which references Lib. With warnings left as warnings both report theirs.
        var engines = new Engines(context) { StopsAtAWarning = true };
        engines.BuildOutput = _ => Located(engines, "src/Lib/C.cs", 4, Unused, "src/Lib/Lib.csproj") + Located(engines, "src/App/A.cs", 5, Unused);
        engines.Sarif = WarningsParityTests.Sarif(("CSharpWarnings::CS0168", "warning", "src/App/A.cs", 5, "The variable 'x' is declared but never used"));
        var result = await RunAsync(engines, "--gate", "-c", "Release");

        // Counted and printed as any warning is, and it fails the gate.
        Assert.AreEqual(1, result.Exit);
        Assert.Contains("dotnet build       0 errors, 2 warnings  (SDK 11.0.101, pinned by global.json, Release, build succeeded, 0.0 s)", result.Output);
        Assert.Contains(string.Join('\n',
            "src/App/A.cs:5: warning CS0168: The variable 'x' is declared but never used  [build + Rider; C# compiler]",
            "src/Lib/C.cs:4: warning CS0168: The variable 'x' is declared but never used  [build only; C# compiler]",
            "",
            "FAIL  0 errors, 2 warnings"), result.Output);
        Assert.Contains("The solution's own `dotnet build` failed, so this command built it in place once more with warnings left as warnings, "
            + "for Rider and the rebuild to read. It removed those outputs afterwards with `dotnet clean -c Release`: "
            + "the repository's next build compiles again instead of finding them up to date.", result.Output);

        // The restore and the build in place run first as the repository runs them, and only after a failure
        // with warnings left as warnings.
        var order = engines.Requests.ToList();
        CollectionAssert.AreEqual(new[] { false, true }, order.Where(Engines.IsRestore).Select(Engines.LeavesWarnings).ToArray());
        CollectionAssert.AreEqual(new[] { false, true }, order.Where(Engines.IsBuildInPlace).Select(Engines.LeavesWarnings).ToArray());
        // What the second build left in place is up to date for the repository's next build, which would skip
        // those projects and pass. The clean comes when both engines have read it, as the repository would run it.
        var clean = order.Single(Engines.IsClean);
        CollectionAssert.AreEqual(new[] { "clean", Path.Combine(engines.Root, "App.slnx") }, clean.Arguments.Take(2).ToArray());
        CollectionAssert.IsSubsetOf(new[] { "-c", "Release" }, clean.Arguments.ToArray());
        Assert.AreEqual(order.Count - 1, order.IndexOf(clean));

        // With --files it removes what it built that way: the projects of the named files.
        var scoped = new Engines(context) { StopsAtAWarning = true };
        var named = await RunAsync(scoped, "--files", "src/App/A.cs", "src/Lib/C.cs");
        Assert.AreEqual(0, named.Exit);
        Assert.Contains("It removed those outputs afterwards with `dotnet clean`:", named.Output);
        CollectionAssert.AreEqual(new[] { Path.Combine(scoped.Root, "src", "App", "App.csproj"), Path.Combine(scoped.Root, "src", "Lib", "Lib.csproj") },
            scoped.Requests.Where(Engines.IsClean).Select(request => request.Arguments[1]).ToArray());
        // A named project whose own build succeeds was built once, and its outputs stay.
        var one = new Engines(context) { StopsAtAWarning = true, StopsOnlyIn = "Lib.csproj" };
        await RunAsync(one, "--files", "src/App/A.cs", "src/Lib/C.cs");
        Assert.AreEqual(3, one.Requests.Count(Engines.IsBuildInPlace));
        CollectionAssert.AreEqual(new[] { Path.Combine(one.Root, "src", "Lib", "Lib.csproj") }, one.Requests.Where(Engines.IsClean).Select(request => request.Arguments[1]).ToArray());
    }

    [TestMethod]
    public async Task OutputsBuiltWithWarningsLeftAsWarnings_AreRemovedAlsoWhenTheRunFails()
    {
        var failing = new Engines(context) { StopsAtAWarning = true, InspectExit = 3 };
        var failed = await RunAsync(failing);
        Assert.AreEqual(2, failed.Exit);
        Assert.Contains("error [inspection-failed]", failed.Error);
        Assert.AreEqual(1, failing.Requests.Count(Engines.IsClean));

        // One project does not compile and another has a warning that counts as an error: the second build in
        // place fails as well, and what it compiled with that warning is removed all the same.
        var mixed = new Engines(context) { StopsAtAWarning = true, BuildInPlaceExit = 1, BuildExit = 1 };
        mixed.BuildOutput = _ => Located(mixed, "src/Lib/C.cs", 3, "error CS0103: The name 'y' does not exist in the current context", "src/Lib/Lib.csproj");
        var listed = await RunAsync(mixed);
        Assert.AreEqual(1, listed.Exit);
        Assert.Contains("It removed those outputs afterwards with `dotnet clean`", listed.Output);
        Assert.AreEqual(1, mixed.Requests.Count(Engines.IsClean));

        // A clean that fails leaves them in place: no result, and the error names the way out.
        var unclean = new Engines(context) { StopsAtAWarning = true, CleanExit = 1 };
        var left = await RunAsync(unclean);
        Assert.AreEqual(2, left.Exit);
        Assert.AreEqual("", left.Output);
        Assert.Contains("error [build-failed]", left.Error);
        Assert.Contains("`dotnet clean` failed (exit 1) after this command built the solution in place with warnings left as warnings.", left.Error);
        Assert.Contains("run `dotnet clean`, then this command again.", left.Error);
        Assert.Contains("MSB3231", left.Error);
    }

    [TestMethod]
    public async Task ARuleChangedBetweenTwoRuns_IsFollowedByTheSecondRun()
    {
        // jb 2026.3.1 keeps the results of Roslyn analyzers in its cache and reports them again after the rule
        // changed (measured on 2026-12-10: CA1822 set to none was still reported until the cache was empty).
        var engines = new Engines(context);
        engines.Write("App.slnx", """<Solution><Project Path="src/App/App.csproj" /></Solution>""");
        var rules = engines.Write(".editorconfig", "[*.cs]\ndotnet_diagnostic.CA1822.severity = warning\n");
        var fromPackage = engines.Write(".cache/packages/rules/1.0.0/Rules.editorconfig", "is_global = true\n");
        engines.RuleFilesOfPackages.Add(fromPackage);
        var analyses = 0;
        engines.InspectFromCache = cache =>
        {
            var kept = Path.Combine(cache, "analyzer-results");
            if (!File.Exists(kept))
            {
                analyses++;
                File.WriteAllText(kept, File.ReadAllText(rules).Contains("CA1822.severity = warning", StringComparison.Ordinal) ? "warning" : "");
            }
            return File.ReadAllText(kept).Length == 0 ? WarningsParityTests.Sarif()
                : WarningsParityTests.Sarif(("CA1822", "warning", "src/App/A.cs", 3, "Member 'M' does not access instance data and can be marked as static"));
        };

        var first = await RunAsync(engines, "--gate");
        Assert.AreEqual(1, first.Exit);
        Assert.Contains("src/App/A.cs:3: warning CA1822", first.Output);
        // The same rules: the cache is used again.
        Assert.AreEqual(first.Output, (await RunAsync(engines, "--gate")).Output);
        Assert.AreEqual(1, analyses);

        engines.Write(".editorconfig", "[*.cs]\ndotnet_diagnostic.CA1822.severity = none\n");
        var second = await RunAsync(engines, "--gate");
        Assert.AreEqual(0, second.Exit);
        Assert.DoesNotContain("CA1822", second.Output);
        Assert.AreEqual(2, analyses);

        // Each of these decides what an engine reports as well: a rule file that a package brings in from its own
        // folder, a project file (NoWarn, an analyzer package's version), and Rider's team-shared settings.
        engines.Write(".cache/packages/rules/1.0.0/Rules.editorconfig", "is_global = true\ndotnet_diagnostic.CA1822.severity = none\n");
        await RunAsync(engines, "--gate");
        Assert.AreEqual(3, analyses);
        engines.Write("src/App/App.csproj", "<Project><PropertyGroup><NoWarn>CA1822</NoWarn></PropertyGroup></Project>");
        await RunAsync(engines, "--gate");
        Assert.AreEqual(4, analyses);
        engines.Write("App.sln.DotSettings", "<wpf:ResourceDictionary />");
        await RunAsync(engines, "--gate", "--files", "src/App/A.cs");
        Assert.AreEqual(5, analyses);
        // A source file is no rule: the cache stays.
        engines.Write("src/App/A.cs", "// edited");
        await RunAsync(engines, "--gate");
        Assert.AreEqual(5, analyses);
        Assert.HasCount(1, engines.Requests.Where(Engines.IsInspection).Select(Engines.CacheHome).Distinct());
    }

    [TestMethod]
    public async Task Build_GoesToAFolderOfItsOwnThatTheRunDeletes()
    {
        var engines = new Engines(context);
        var before = Directory.EnumerateFileSystemEntries(engines.Root, "*", SearchOption.AllDirectories).Where(path => !path.StartsWith(engines.Cache, StringComparison.Ordinal)).Order().ToArray();
        Assert.AreEqual(0, (await RunAsync(engines)).Exit);
        engines.BuildExit = 1; // fails without a diagnostic
        Assert.AreEqual(2, (await RunAsync(engines)).Exit);

        Assert.HasCount(2, engines.ArtifactFolders.Distinct());
        foreach (var folder in engines.ArtifactFolders)
        {
            Assert.StartsWith(Path.Combine(engines.Cache, "runs") + Path.DirectorySeparatorChar, folder);
            Assert.EndsWith(Path.DirectorySeparatorChar.ToString(), folder);
            Assert.IsFalse(Directory.Exists(folder));
        }
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(Path.Combine(engines.Cache, "runs")));
        CollectionAssert.AreEqual(before, Directory.EnumerateFileSystemEntries(engines.Root, "*", SearchOption.AllDirectories)
            .Where(path => !path.StartsWith(engines.Cache, StringComparison.Ordinal)).Order().ToArray());
    }

    [TestMethod]
    public async Task Findings_AreMarkedWithTheirEngineAndSourceAndFail()
    {
        var engines = new Engines(context);
        engines.BuildOutput = _ => Located(engines, "src/App/A.cs", 5, Unused)
            + Located(engines, "src/App/A.cs", 9, "warning MA0004: Use Task.ConfigureAwait(false) (https://example.test/MA0004)");
        engines.Sarif = WarningsParityTests.Sarif(
            ("CSharpWarnings::CS0168", "warning", "src/App/A.cs", 5, "The variable 'x' is declared but never used"),
            ("RedundantUsingDirective", "warning", "src/App/Sub/B.cs", 1, "Using directive is not required by the code\nand can be safely removed"),
            ("RedundantUsingDirective", "warning", "src/Lib/C.cs", 2, "Using directive is not required by the code"),
            ("CSharpWarnings::CS8655", "warning", "src/Lib/C.cs", 7, "The 'switch' expression does not handle some null inputs"));
        var result = await RunAsync(engines);

        Assert.AreEqual(1, result.Exit);
        Assert.Contains("dotnet build       0 errors, 2 warnings", result.Output);
        Assert.Contains("Rider inspections  0 errors, 4 warnings", result.Output);
        Assert.Contains(string.Join('\n',
            "warning  CS0168 (1)  ·  C# compiler",
            "  src/App/A.cs:5  build + Rider  The variable 'x' is declared but never used"), result.Output);
        Assert.Contains(string.Join('\n',
            "warning  CS8655 (1)  ·  Rider's own copy of compiler diagnostic CS8655",
            "  src/Lib/C.cs:7  Rider only     The 'switch' expression does not handle some null inputs",
            "  the compiler does not report this here: Rider's analysis differs from the compiler's"), result.Output);
        Assert.Contains(string.Join('\n',
            "warning  MA0004 (1)  ·  analyzer from a package or project reference",
            "  src/App/A.cs:9  build only     Use Task.ConfigureAwait(false)",
            "  docs: https://example.test/MA0004"), result.Output);
        // Every place is listed, and a message stays on one line.
        Assert.Contains(string.Join('\n',
            "warning  RedundantUsingDirective (2)  ·  ReSharper inspection (Rider's own engine; dotnet build never runs it)",
            "  src/App/Sub/B.cs:1  Rider only     Using directive is not required by the code …",
            "  src/Lib/C.cs:2      Rider only     Using directive is not required by the code"), result.Output);
        Assert.DoesNotContain("and can be safely removed", result.Output);
        Assert.EndsWith("\nFAIL  0 errors, 5 warnings\n", result.Output);
    }

    [TestMethod]
    public async Task AWarningWithoutAnId_IsListedAsTheBuildPrintsIt()
    {
        // A tool that a task runs can print `tool : warning : text`; MSBuild raises it without a code.
        var engines = new Engines(context);
        engines.BuildOutput = _ => WarningsParityTests.Raised("warning", "", "EXEC", 0, "the generator skipped 2 files", Path.Combine(engines.Root, "src/App/App.csproj")) + "\n";
        var result = await RunAsync(engines);
        Assert.AreEqual(1, result.Exit);
        Assert.Contains(string.Join('\n',
            "warning  no ID (1)  ·  a task or a tool of the build, which gives this message no ID",
            "  (no file)  build only     the generator skipped 2 files"), result.Output);
        Assert.Contains("(no file): warning : the generator skipped 2 files  [build only; a task or a tool of the build, which gives this message no ID]\n\nFAIL  0 errors, 1 warning\n",
            (await RunAsync(engines, "--gate")).Output);
    }

    [TestMethod]
    public async Task ManyPlacesOfOneRule_AreAllPrinted()
    {
        var engines = new Engines(context)
        {
            Sarif = WarningsParityTests.Sarif([.. Enumerable.Range(0, 12).Select(index => ("CheckNamespace", "warning", $"src/App/F{index:00}.cs", 1, "Namespace does not correspond to file location"))])
        };
        var result = await RunAsync(engines);
        Assert.Contains("CheckNamespace (12)", result.Output);
        for (var index = 0; index < 12; index++) Assert.Contains($"src/App/F{index:00}.cs:1", result.Output);
        Assert.DoesNotContain("more in", result.Output);
    }

    [TestMethod]
    public async Task Suggestions_AreListedWithAllAndNeverFail()
    {
        var engines = new Engines(context) { Sarif = WarningsParityTests.Sarif(("UnusedMember.Global", "note", "src/App/A.cs", 3, "Method 'M' is never used")) };
        var result = await RunAsync(engines, "--all");
        Assert.AreEqual(0, result.Exit);
        Assert.Contains("--severity=SUGGESTION", engines.Inspect.Arguments.ToArray());
        Assert.Contains("Rider inspections  0 errors, 0 warnings, 1 suggestion", result.Output);
        Assert.Contains("note     UnusedMember.Global (1)", result.Output);
        Assert.EndsWith("\nPASS  no warnings or errors; 1 suggestion listed, which do not fail\n", result.Output);
    }

    [TestMethod]
    public async Task Files_LimitBothEnginesAndTheReportToTheNamedFiles()
    {
        var engines = new Engines(context);
        engines.BuildOutput = project => Located(engines, "src/App/A.cs", 5, Unused) + Located(engines, "src/App/Sub/B.cs", 6, Unused)
            + WarningsParityTests.Raised("warning", "NU1603", Path.Combine(engines.Root, "src/App/App.csproj"), 0, "App depends on X", project) + "\n";
        engines.Sarif = WarningsParityTests.Sarif(
            ("RedundantUsingDirective", "warning", "src/App/Sub/B.cs", 1, "Using directive is not required by the code"),
            ("RedundantUsingDirective", "warning", "src/App/A.cs", 1, "Using directive is not required by the code"));
        // Relative to the current folder, or absolute.
        var result = await RunAsync(engines, "--files", "src/App/Sub/B.cs", Path.Combine(engines.Root, "src", "Lib", "C.cs"));

        Assert.AreEqual(1, result.Exit);
        Assert.Contains("--include=src/App/Sub/B.cs;src/Lib/C.cs", engines.Inspect.Arguments.ToArray());
        // The build compiles the project above each file instead of the solution.
        CollectionAssert.AreEquivalent(new[] { Path.Combine(engines.Root, "src", "App", "App.csproj"), Path.Combine(engines.Root, "src", "Lib", "Lib.csproj") },
            engines.Requests.Where(Engines.IsRebuild).Select(request => request.Arguments[1]).ToArray());
        Assert.Contains("files              src/App/Sub/B.cs, src/Lib/C.cs  ·  built: src/App/App.csproj, src/Lib/Lib.csproj", result.Output);
        Assert.Contains("src/App/Sub/B.cs:6", result.Output);
        Assert.Contains("src/App/Sub/B.cs:1", result.Output);
        Assert.DoesNotContain("A.cs", result.Output);
        Assert.DoesNotContain("NU1603", result.Output);
        Assert.Contains("dotnet build       0 errors, 1 warning ", result.Output);
        Assert.EndsWith("\nFAIL  0 errors, 2 warnings\n", result.Output);
    }

    [TestMethod]
    public async Task Files_WithoutOneProjectAboveThemBuildTheWholeSolution()
    {
        var engines = new Engines(context);
        var props = engines.Write("Directory.Build.props", "<Project />");
        await RunAsync(engines, "--files", props, "src/App/A.cs");
        Assert.AreEqual(Path.Combine(engines.Root, "App.slnx"), engines.Build.Arguments[1]);
    }

    [TestMethod]
    public async Task Files_AnErrorElsewhereThatStopsTheBuildStaysInTheReport()
    {
        var engines = new Engines(context) { BuildExit = 1 };
        engines.BuildOutput = _ => Located(engines, "src/Lib/C.cs", 3, "error CS0103: The name 'y' does not exist in the current context", "src/Lib/Lib.csproj")
            + Located(engines, "src/Lib/C.cs", 4, Unused, "src/Lib/Lib.csproj");
        var result = await RunAsync(engines, "--files", "src/App/A.cs");

        Assert.AreEqual(1, result.Exit);
        Assert.Contains("build failed", result.Output);
        Assert.Contains("src/Lib/C.cs:3  build only     The name 'y' does not exist in the current context", result.Output);
        Assert.Contains("Its errors outside the named files are listed, because they stop the build.", result.Output);
        Assert.DoesNotContain("CS0168", result.Output);
        Assert.EndsWith("\nFAIL  1 error, 0 warnings\n", result.Output);
    }

    [TestMethod]
    public async Task Files_MissingOrOutsideTheSolutionFolderAreRefused()
    {
        var engines = new Engines(context);
        var missing = await RunAsync(engines, "--files", "src/App/Missing.cs", "--json");
        Assert.AreEqual(2, missing.Exit);
        Assert.Contains("file-not-found", missing.Output);
        var outside = await RunAsync(engines, Path.Combine(engines.Root, "src", "App", "App.csproj"), "--files", Path.Combine(engines.Root, "src", "Lib", "C.cs"));
        Assert.AreEqual(2, outside.Exit);
        Assert.Contains("error [invalid-argument]", outside.Error);
        Assert.IsEmpty(engines.Requests);
    }

    [TestMethod]
    public async Task Gate_PrintsOnlyWhatFailsInAnOrderThatDoesNotDependOnTheEngines()
    {
        (string, string, string, int, string)[] rider =
        [
            ("RedundantUsingDirective", "warning", "src/Lib/C.cs", 2, "Using directive is not required by the code"),
            ("UnusedMember.Global", "note", "src/App/A.cs", 3, "Method 'M' is never used"),
            ("CSharpWarnings::CS0168", "warning", "src/App/A.cs", 5, "The variable 'x' is declared but never used"),
            (".CSharpErrors", "error", "src/App/Sub/B.cs", 4, "Cannot resolve symbol 'Stage'")
        ];
        var engines = new Engines(context);
        engines.BuildOutput = _ => Located(engines, "src/App/A.cs", 5, Unused) + Located(engines, "src/App/A.cs", 2, Unused);
        engines.Sarif = WarningsParityTests.Sarif(rider);
        var result = await RunAsync(engines, "--gate");

        Assert.AreEqual(1, result.Exit);
        Assert.Contains("ref warnings --gate  ", result.Output);
        Assert.Contains(string.Join('\n',
            "src/App/A.cs:2: warning CS0168: The variable 'x' is declared but never used  [build only; C# compiler]",
            "src/App/A.cs:5: warning CS0168: The variable 'x' is declared but never used  [build + Rider; C# compiler]",
            "src/App/Sub/B.cs:4: error compiler error: Cannot resolve symbol 'Stage'  [Rider only; compiler error as Rider parses the code]",
            "src/Lib/C.cs:2: warning RedundantUsingDirective: Using directive is not required by the code  [Rider only; ReSharper inspection (Rider's own engine; dotnet build never runs it)]",
            "",
            "FAIL  1 error, 3 warnings"), result.Output);
        Assert.DoesNotContain("UnusedMember.Global", result.Output);
        Assert.Contains("Rider reports 1 compiler error where the build, which succeeded, reports none", result.Output);

        // The same findings in another order of arrival give the same output.
        engines.BuildOutput = _ => Located(engines, "src/App/A.cs", 2, Unused) + Located(engines, "src/App/A.cs", 5, Unused);
        engines.Sarif = WarningsParityTests.Sarif([.. rider.Reverse()]);
        Assert.AreEqual(result.Output, (await RunAsync(engines, "--gate")).Output);
    }

    [TestMethod]
    public async Task Gate_NeedsJbPinnedInTheRepository()
    {
        var engines = new Engines(context) { Manifest = null };
        var gate = await RunAsync(engines, "--gate");
        Assert.AreEqual(2, gate.Exit);
        Assert.AreEqual("", gate.Output);
        Assert.Contains("error [tool-not-pinned]", gate.Error);
        Assert.Contains("dotnet tool install JetBrains.ReSharper.GlobalTools", gate.Error);
        Assert.IsFalse(engines.Requests.Any(request => request.Arguments[0] is "build" or "restore" || request.Arguments.Contains("inspectcode")));

        // Without --gate the global jb runs, and the report says so.
        var global = await RunAsync(engines);
        Assert.AreEqual(0, global.Exit);
        Assert.AreEqual("jb", engines.Inspect.Executable);
        Assert.AreEqual("inspectcode", engines.Inspect.Arguments[0]);
        Assert.StartsWith(Path.Combine(engines.Cache, "inspectcode", "global", "App-"), Engines.CacheHome(engines.Inspect));
        Assert.Contains("(JetBrains Inspect Code 2026.3.2, global jb, 0.0 s)", global.Output);
        Assert.Contains("No tool manifest pins JetBrains.ReSharper.GlobalTools, so this run used the global jb", global.Output);

        var contradictory = await RunAsync(new Engines(context), "--gate", "--all");
        Assert.AreEqual(2, contradictory.Exit);
        Assert.Contains("error [invalid-argument]", contradictory.Error);
    }

    [TestMethod]
    public async Task ACheckThatCouldNotRun_ExitsTwoAndNeverPasses()
    {
        async Task<string> Failure(Action<Engines> arrange, string code)
        {
            var engines = new Engines(context);
            arrange(engines);
            var result = await RunAsync(engines);
            Assert.AreEqual(2, result.Exit, code);
            Assert.AreEqual("", result.Output, code);
            Assert.Contains($"error [{code}]", result.Error);
            Assert.DoesNotContain("PASS", result.Error);
            Assert.IsEmpty(Directory.EnumerateFileSystemEntries(Path.Combine(engines.Cache, "runs")), code);
            return result.Error;
        }

        Assert.Contains("Unhandled exception in the tool", await Failure(engines => { engines.InspectExit = 3; engines.InspectOutput = "Analyzing files\nUnhandled exception in the tool"; }, "inspection-failed"));
        await Failure(engines => engines.Sarif = null, "inspection-failed");
        Assert.Contains("Run `dotnet tool restore`", await Failure(engines =>
        {
            engines.InspectExit = 1;
            engines.Sarif = null;
            engines.InspectOutput = "Run \"dotnet tool restore\" to make the \"jb\" command available.";
        }, "inspection-failed"));
        await Failure(engines => engines.Sarif = "{ not sarif", "invalid-artifact");
        await Failure(engines => engines.Sarif = """{"runs": [{"results": [], "invocations": [{"executionSuccessful": false}]}]}""", "inspection-failed");
        // MSBuild prints an error of its command line without raising it, so the console text is the evidence.
        Assert.Contains("MSB1009", await Failure(engines => { engines.BuildExit = 1; engines.BuildConsole = "MSBUILD : error MSB1009: Project file does not exist.\n"; }, "build-failed"));
        // The same when it could not load the logger; a build that succeeds without it has told nothing.
        Assert.Contains("MSB1021", await Failure(engines => { engines.BuildExit = 1; engines.LoggerMissing = true; engines.BuildConsole = "MSBUILD : error MSB1021: Cannot create an instance of the logger.\n"; }, "build-failed"));
        Assert.Contains("succeeded without loading RefTrace's logger", await Failure(engines => engines.LoggerMissing = true, "build-failed"));
        Assert.Contains("no JSON", await Failure(engines => engines.BuildOutput = _ => "half a li", "invalid-artifact"));
        Assert.Contains("dotnet new tool-manifest", await Failure(engines => { engines.Manifest = null; engines.JbMissing = true; }, "tool-unavailable"));

        var noSdk = new Engines(context) { Sdk = "" };
        var unavailable = await RunAsync(noSdk, "--json");
        Assert.AreEqual(2, unavailable.Exit);
        using var json = JsonDocument.Parse(unavailable.Output);
        Assert.AreEqual("error", json.RootElement.GetProperty("kind").GetString());
        Assert.AreEqual("sdk-unavailable", json.RootElement.GetProperty("data").GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task BuildErrors_FailWithExitOneAndSayTheBuildColumnCanBeIncomplete()
    {
        var engines = new Engines(context) { BuildExit = 1 };
        engines.BuildOutput = _ => Located(engines, "src/App/A.cs", 3, "error CS0103: The name 'y' does not exist in the current context");
        engines.Sarif = WarningsParityTests.Sarif((".CSharpErrors", "error", "src/App/A.cs", 3, "Cannot resolve symbol 'y'"));
        var result = await RunAsync(engines);
        Assert.AreEqual(1, result.Exit);
        Assert.Contains("dotnet build       1 error, 0 warnings  (SDK 11.0.101, pinned by global.json, build failed, 0.0 s)", result.Output);
        Assert.Contains("error    CS0103 (1)  ·  C# compiler", result.Output);
        Assert.Contains("src/App/A.cs:3  build + Rider  Cannot resolve symbol 'y'", result.Output);
        // The projects behind an error report nothing, so the list is complete only after the error is fixed.
        Assert.Contains("A project with an error may stop before every analyzer ran, and the projects that reference it are not compiled, "
            + "so the build column can be incomplete: fix the errors and run again.", result.Output);
        Assert.DoesNotContain("Rider can't resolve", result.Output);
        Assert.DoesNotContain("jb most likely misreads", result.Output);
    }

    [TestMethod]
    public async Task Json_CarriesTheSameReportWithPathsRelativeToTheSolution()
    {
        var engines = new Engines(context);
        engines.Write("global.json", """
            {
              // the SDK accepts comments
              "sdk": { "version": "11.0.100", "rollForward": "latestPatch" },
            }
            """);
        engines.BuildOutput = _ => Located(engines, "src/App/A.cs", 5, Unused);
        engines.Sarif = WarningsParityTests.Sarif(("InconsistentNaming", "warning", "src/App/A.cs", 8, "Name 'cap' does not match rule 'Local constants'."),
            ("InconsistentNaming", "warning", "src/App/A.cs", 8, "Name 'cap' does not match rule 'Local constants'."));
        var result = await RunAsync(engines, "--json", "--files", "src/App/A.cs");

        Assert.AreEqual(1, result.Exit);
        Assert.AreEqual("", result.Error);
        using var json = JsonDocument.Parse(result.Output);
        Assert.AreEqual(2, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual("warnings", json.RootElement.GetProperty("kind").GetString());
        var data = json.RootElement.GetProperty("data");
        Assert.AreEqual("fail", data.GetProperty("verdict").GetString());
        // The naming finding was reported twice at one place and counts twice, as in Rider's own total.
        Assert.AreEqual((0, 3, 0), (data.GetProperty("errors").GetInt32(), data.GetProperty("warnings").GetInt32(), data.GetProperty("suggestions").GetInt32()));
        Assert.AreEqual(2, data.GetProperty("rider").GetProperty("warnings").GetInt32());
        Assert.AreEqual(Path.Combine(engines.Root, "App.slnx"), data.GetProperty("solution").GetString());
        Assert.AreEqual("src/App/A.cs", data.GetProperty("files")[0].GetString());
        var build = data.GetProperty("build");
        Assert.AreEqual(("11.0.101", "global.json", "11.0.100"), (build.GetProperty("sdkVersion").GetString(), build.GetProperty("globalJson").GetString(), build.GetProperty("pinnedSdkVersion").GetString()));
        Assert.AreEqual("src/App/App.csproj", build.GetProperty("targets")[0].GetString());
        Assert.IsFalse(build.TryGetProperty("configuration", out _));
        var rider = data.GetProperty("rider");
        Assert.AreEqual(("tool-manifest", "dotnet-tools.json", "2026.3.2", "2026.3.2"),
            (rider.GetProperty("origin").GetString(), rider.GetProperty("manifest").GetString(), rider.GetProperty("pinnedVersion").GetString(), rider.GetProperty("version").GetString()));
        Assert.AreEqual(4, rider.GetProperty("disabledSettingsLayers").GetArrayLength());
        var notes = string.Join('\n', data.GetProperty("notes").EnumerateArray().Select(note => note.GetString()));
        Assert.DoesNotContain("pins SDK", notes);
        Assert.Contains("Local constants", notes);
        var findings = data.GetProperty("findings").EnumerateArray().ToArray();
        Assert.HasCount(2, findings);
        Assert.AreEqual(("warning", "CS0168", "src/App/A.cs", 5, "build only", "C# compiler", 1),
            (findings[0].GetProperty("level").GetString(), findings[0].GetProperty("code").GetString(), findings[0].GetProperty("path").GetString(),
                findings[0].GetProperty("line").GetInt32(), findings[0].GetProperty("where").GetString(), findings[0].GetProperty("source").GetString(), findings[0].GetProperty("count").GetInt32()));
        Assert.IsFalse(findings[0].TryGetProperty("note", out _));
        Assert.AreEqual(("InconsistentNaming", "Rider only", 2, "ConstraintViolation"),
            (findings[1].GetProperty("code").GetString(), findings[1].GetProperty("where").GetString(), findings[1].GetProperty("count").GetInt32(), findings[1].GetProperty("riderCategory").GetString()));
        Assert.EndsWith("/InconsistentNaming.html", findings[1].GetProperty("help").GetString());
        // What NoWarn hides, and the times: nothing is hidden here, and the test's clock stands still. The
        // project of the named file was built, but this solution does not list it, so its NoWarn was not read.
        Assert.AreEqual(0, data.GetProperty("noWarn").GetArrayLength());
        Assert.AreEqual(0, data.GetProperty("projects").GetInt32());
        Assert.AreEqual(0.0, data.GetProperty("seconds").GetProperty("total").GetDouble());
    }

    [TestMethod]
    public async Task IdsThatNoWarnHides_AreNamedInTheHeaderAndAreNoFindings()
    {
        var engines = new Engines(context);
        engines.Write("App.slnx", """<Solution><Project Path="Lib/Lib.csproj" /><Project Path="src/App/App.csproj" /><Project Path="tests/Tests/Tests.csproj" /></Solution>""");
        // MSBuild's answer for the library of Recorded/warnings/README.md with two IDs in its NoWarn, recorded with
        // SDK 11.0.101 on 2026-12-10. With them the build raised nothing and jb 2026.3.1 reported nothing.
        engines.Write("Lib/Lib.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><NoWarn>$(NoWarn);CS1574;NETSDK1212</NoWarn></PropertyGroup></Project>""");
        engines.Write("Lib/Worker.cs", "");
        engines.Evaluations["Lib.csproj"] = WarningsParityTests.Recorded("shapes.nowarn.evaluation.json", engines.Root);
        // A bare number is a warning of the project's compiler; CS1591 and CA1014 are in no file of the folder,
        // as when an SDK or a package sets them.
        engines.Write("src/Directory.Build.props", "<Project><PropertyGroup><NoWarn>$(NoWarn);618</NoWarn></PropertyGroup></Project>");
        engines.NoWarn["App.csproj"] = "1701;1702;0618;CS1591;ca1014";
        engines.Write("tests/Directory.Build.props", "<Project><PropertyGroup><NoWarn>$(NoWarn),CA1707</NoWarn></PropertyGroup></Project>");
        engines.Write("tests/Tests/Tests.csproj", "<Project />");
        engines.NoWarn["Tests.csproj"] = ";CA1707;CS1591; CA1014 ;;IL2121";
        var result = await RunAsync(engines);

        // What is hidden is no finding: nothing is counted, and the run passes. The list is compared from its
        // heading to the verdict, so an ID more or less fails here, one of the .NET SDK's own entries included:
        // those are left out, 1701 and 1702, and IL2121 where trim analysis is on.
        Assert.AreEqual(0, result.Exit);
        Assert.Contains(string.Join('\n',
            "  NoWarn             hides findings with these IDs from the build and from Rider, so this report cannot list them:",
            "                     CA1014, CS1591 in src/App/App.csproj, tests/Tests/Tests.csproj; no NoWarn in a project, .props or .targets file here names them: an SDK, a package or another property does",
            "                     CA1707 in tests/Tests/Tests.csproj; named in tests/Directory.Build.props",
            "                     CS0618 in src/App/App.csproj; named in src/Directory.Build.props",
            "                     CS1574, NETSDK1212 in Lib/Lib.csproj; named in Lib/Lib.csproj",
            "",
            "PASS  no warnings or errors"), result.Output);
        Assert.Contains("dotnet build       0 errors, 0 warnings", result.Output);
        // No line of it has the shape of a diagnostic, which a gate's log is searched for.
        Assert.DoesNotMatchRegex(@"(?im)\b(warning|error)\s+[A-Z]+\d+\s*:|(^|:\s+)(warning|error)\s*:", result.Output);

        // The gate says it too: it is what the gate did not judge.
        var gate = await RunAsync(engines, "--gate");
        Assert.AreEqual(0, gate.Exit);
        Assert.Contains("CS1574, NETSDK1212 in Lib/Lib.csproj; named in Lib/Lib.csproj\n\nPASS  no warnings or errors\n", gate.Output);

        using var json = JsonDocument.Parse((await RunAsync(engines, "--json")).Output);
        var data = json.RootElement.GetProperty("data");
        Assert.AreEqual(("pass", 0, 3), (data.GetProperty("verdict").GetString(), data.GetProperty("warnings").GetInt32(), data.GetProperty("projects").GetInt32()));
        Assert.IsEmpty(data.GetProperty("findings").EnumerateArray());
        CollectionAssert.AreEqual(new[]
        {
            "CA1014 | src/App/App.csproj, tests/Tests/Tests.csproj | ",
            "CA1707 | tests/Tests/Tests.csproj | tests/Directory.Build.props",
            "CS0618 | src/App/App.csproj | src/Directory.Build.props",
            "CS1574 | Lib/Lib.csproj | Lib/Lib.csproj",
            "CS1591 | src/App/App.csproj, tests/Tests/Tests.csproj | ",
            "NETSDK1212 | Lib/Lib.csproj | Lib/Lib.csproj"
        }, data.GetProperty("noWarn").EnumerateArray().Select(id => string.Join(" | ", id.GetProperty("id").GetString(),
            string.Join(", ", id.GetProperty("projects").EnumerateArray().Select(project => project.GetProperty("path").GetString())),
            string.Join(", ", id.GetProperty("namedIn").EnumerateArray().Select(file => file.GetString())))).ToArray());

        // With --files it covers the projects that are built for them.
        var named = await RunAsync(engines, "--files", "Lib/Worker.cs");
        Assert.Contains("CS1574, NETSDK1212 in Lib/Lib.csproj; named in Lib/Lib.csproj", named.Output);
        Assert.DoesNotContain("CA1707", named.Output);

        // An ID that every project hides takes one short line. A project that hides one for a single target
        // framework says so: its findings for the other framework are in the report.
        var all = new Engines(context);
        all.Write("App.slnx", """<Solution><Project Path="src/App/App.csproj" /><Project Path="src/Lib/Lib.csproj" /></Solution>""");
        all.NoWarn["App.csproj"] = "1701;1702;CS1591";
        all.TargetFrameworks["Lib.csproj"] = "netstandard2.0;net11.0";
        all.NoWarn["Lib.csproj"] = "1701;1702;CS1591";
        all.NoWarn["Lib.csproj|net11.0"] = "1701;1702;CS1591;CS1574";
        var partly = await RunAsync(all);
        Assert.Contains(string.Join('\n',
            "                     CS1574 in src/Lib/Lib.csproj (net11.0 only); no NoWarn in a project, .props or .targets file here names it: an SDK, a package or another property does",
            "                     CS1591 in every project; no NoWarn in a project, .props or .targets file here names it: an SDK, a package or another property does",
            ""), partly.Output);
        using var partlyJson = JsonDocument.Parse((await RunAsync(all, "--json")).Output);
        Assert.AreEqual("""[{"path":"src/Lib/Lib.csproj","frameworks":["net11.0"]}]""",
            partlyJson.RootElement.GetProperty("data").GetProperty("noWarn")[0].GetProperty("projects").GetRawText());
    }

    [TestMethod]
    public async Task Times_OfEachEngineAndOfTheWholeRunAreInTheHeaderAndInJson()
    {
        // The fake engines answer one after the other, so here the whole run is the sum of its parts; the real
        // build and Rider run side by side.
        var engines = new Engines(context) { RestoreSeconds = 0.26, BuildInPlaceSeconds = 1.5, BuildSeconds = 6.04, InspectSeconds = 61.98 };
        var result = await RunAsync(engines, "--gate");
        Assert.AreEqual(0, result.Exit);
        Assert.Contains("  dotnet build       0 errors, 0 warnings  (SDK 11.0.101, pinned by global.json, build succeeded, 6.0 s)\n", result.Output);
        Assert.Contains("  Rider inspections  0 errors, 0 warnings  (JetBrains Inspect Code 2026.3.2, jb 2026.3.2 pinned in dotnet-tools.json, 62.0 s)\n", result.Output);
        Assert.Contains("  time               69.8 s in all: restore 0.3 s, build in place 1.5 s, then the build and Rider side by side\n", result.Output);

        // With --files each named project is built in place and rebuilt on its own, and the times add up.
        using var json = JsonDocument.Parse((await RunAsync(engines, "--json", "--files", "src/App/A.cs", "src/Lib/C.cs")).Output);
        Assert.AreEqual("""{"total":77.3,"restore":0.3,"buildInPlace":3,"build":12.1,"rider":62}""", json.RootElement.GetProperty("data").GetProperty("seconds").GetRawText());
    }

    [TestMethod]
    public async Task RiderInstalledInAnotherVersion_IsNamedOutsideTheGate()
    {
        var engines = new Engines(context);
        var app = Path.Combine(engines.Root, ".cache", "Rider.app");
        engines.Write(".cache/Rider.app/Contents/Info.plist", "<plist><dict><key>CFBundleShortVersionString</key><string>2026.3.3</string></dict></plist>");
        async Task<string> Output(params string[] arguments)
        {
            await using var output = new StringWriter();
            await CliApplication.RunAsync(["warnings", .. arguments], output, TextWriter.Null, packageSource: null, context.CancellationToken, engines.Host with { RiderApps = [app] });
            return output.ToString();
        }

        Assert.Contains("jb 2026.3.2 is older than Rider 2026.3.3, so Rider can show findings that this report doesn't: dotnet tool update JetBrains.ReSharper.GlobalTools --version 2026.3.3", await Output());
        // Which Rider a machine has is no property of the commit.
        Assert.DoesNotContain("Rider 2026.3.3", await Output("--gate"));
    }

    [TestMethod]
    public async Task RiderOnly_StartsNoRebuildAndSaysThatTheBuildWasNotRun()
    {
        // What the rebuild would give if it started: a warning of the build, after six seconds.
        Engines Solution()
        {
            var solution = new Engines(context) { RestoreSeconds = 0.26, BuildInPlaceSeconds = 1.5, BuildSeconds = 6.04, InspectSeconds = 61.98 };
            solution.BuildOutput = _ => Located(solution, "src/App/A.cs", 5, Unused);
            return solution;
        }
        var engines = Solution();
        var result = await RunAsync(engines, "--gate", "-c", "Release", "--rider-only");

        Assert.AreEqual(0, result.Exit);
        Assert.AreEqual("", result.Error);
        // The build's line has no counts, no result and no time of a rebuild, and the verdict is Rider's.
        Assert.AreEqual(string.Join('\n',
            $"ref warnings --gate --rider-only  {Path.GetFileName(engines.Root)}/App.slnx",
            "  dotnet build       not run (--rider-only): this report has none of the build's warnings and errors  (SDK 11.0.101, pinned by global.json, Release, build in place succeeded)",
            "  Rider inspections  0 errors, 0 warnings  (JetBrains Inspect Code 2026.3.2, jb 2026.3.2 pinned in dotnet-tools.json, 62.0 s)",
            "  settings           Rider: .editorconfig and the team-shared .DotSettings layers, solution-wide analysis off; off: GlobalAll, GlobalPerProduct, SolutionPersonal, ProjectPersonal",
            "  time               63.7 s in all: restore 0.3 s, build in place 1.5 s, then Rider",
            "",
            "PASS  no warnings or errors from Rider; the build was not run (--rider-only)",
            ""), result.Output);

        // The solution is restored and built in place as without the option, each once and as the repository
        // runs them, and jb reads those outputs. No rebuild starts, so the run folder gets no build.
        var target = Path.Combine(engines.Root, "App.slnx");
        var order = engines.Requests.ToList();
        Assert.IsFalse(order.Any(Engines.IsRebuild));
        Assert.IsEmpty(engines.ArtifactFolders);
        CollectionAssert.AreEqual(new[] { false }, order.Where(Engines.IsRestore).Select(Engines.LeavesWarnings).ToArray());
        var inPlace = order.Single(Engines.IsBuildInPlace);
        CollectionAssert.AreEqual(new[] { "build", target, "--no-restore" }, inPlace.Arguments.Take(3).ToArray());
        CollectionAssert.IsSubsetOf(new[] { "-c", "Release" }, inPlace.Arguments.ToArray());
        Assert.IsFalse(inPlace.Arguments.Any(argument => argument.StartsWith("-p:", StringComparison.Ordinal)));
        var inspect = order.Single(Engines.IsInspection);
        Assert.IsLessThan(order.IndexOf(inPlace), order.IndexOf(engines.Restore));
        Assert.IsLessThan(order.IndexOf(inspect), order.IndexOf(inPlace));
        CollectionAssert.IsSubsetOf(new[] { "--no-build", "--severity=WARNING" }, inspect.Arguments.ToArray());
        Assert.IsFalse(order.Any(Engines.IsClean));
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(Path.Combine(engines.Cache, "runs")));
        Assert.AreEqual(result.Output, (await RunAsync(engines, "--gate", "-c", "Release", "--rider-only", "--plain")).Output);

        // Without the option the same solution is rebuilt, and the build's warning fails the run.
        var both = Solution();
        var rebuilt = await RunAsync(both, "--gate", "-c", "Release");
        Assert.AreEqual(1, rebuilt.Exit);
        Assert.HasCount(1, both.Requests.Where(Engines.IsRebuild));
        Assert.Contains("\n  dotnet build       0 errors, 1 warning  (SDK 11.0.101, pinned by global.json, Release, build succeeded, 6.0 s)\n", rebuilt.Output);
        Assert.Contains("\n  time               69.8 s in all: restore 0.3 s, build in place 1.5 s, then the build and Rider side by side\n", rebuilt.Output);
        Assert.EndsWith("  [build only; C# compiler]\n\nFAIL  0 errors, 1 warning\n", rebuilt.Output);

        var contradictory = await RunAsync(Solution(), "--gate", "--all", "--rider-only");
        Assert.AreEqual(2, contradictory.Exit);
        Assert.Contains("error [invalid-argument]", contradictory.Error);
    }

    [TestMethod]
    public async Task RiderOnly_RidersFindingsAloneDecideTheVerdictAndAreMarkedAsRiders()
    {
        var engines = new Engines(context);
        // A finding that only the rebuild would report is in no report of this mode.
        engines.BuildOutput = _ => Located(engines, "src/App/A.cs", 9, "warning MA0004: Use Task.ConfigureAwait(false)");
        engines.Sarif = WarningsParityTests.Sarif(
            ("CSharpWarnings::CS0168", "warning", "src/App/A.cs", 5, "The variable 'x' is declared but never used"),
            ("RedundantUsingDirective", "warning", "src/Lib/C.cs", 2, "Using directive is not required by the code"),
            ("UnusedMember.Global", "note", "src/App/A.cs", 3, "Method 'M' is never used"));
        var result = await RunAsync(engines, "--rider-only", "--all");

        Assert.AreEqual(1, result.Exit);
        Assert.Contains("--severity=SUGGESTION", engines.Inspect.Arguments.ToArray());
        Assert.StartsWith(string.Join('\n',
            $"ref warnings --rider-only  {Path.GetFileName(engines.Root)}/App.slnx",
            "  dotnet build       not run (--rider-only): this report has none of the build's warnings and errors  (SDK 11.0.101, pinned by global.json, build in place succeeded)",
            "  Rider inspections  0 errors, 2 warnings, 1 suggestion  (JetBrains Inspect Code 2026.3.2, "), result.Output);
        Assert.Contains(string.Join('\n',
            "warning  CS0168 (1)  ·  Rider's own copy of compiler diagnostic CS0168",
            "  src/App/A.cs:5  Rider only     The variable 'x' is declared but never used"), result.Output);
        Assert.Contains("warning  RedundantUsingDirective (1)  ·  ReSharper inspection (Rider's own engine; dotnet build never runs it)\n  src/Lib/C.cs:2  Rider only  ", result.Output);
        Assert.Contains("note     UnusedMember.Global (1)", result.Output);
        // Whether the compiler reports Rider's copy of its warning, too, no build of this run has said.
        Assert.DoesNotContain("the compiler does not report this here", result.Output);
        foreach (var absent in new[] { "MA0004", "build only", "build + Rider", "0 errors, 0 warnings", "build succeeded" }) Assert.DoesNotContain(absent, result.Output);
        Assert.EndsWith("\nFAIL  0 errors, 2 warnings from Rider; the build was not run (--rider-only)\n", result.Output);

        var gate = await RunAsync(engines, "--rider-only", "--gate");
        Assert.AreEqual(1, gate.Exit);
        Assert.EndsWith(string.Join('\n',
            "src/App/A.cs:5: warning CS0168: The variable 'x' is declared but never used  [Rider only; Rider's own copy of compiler diagnostic CS0168]",
            "src/Lib/C.cs:2: warning RedundantUsingDirective: Using directive is not required by the code  [Rider only; ReSharper inspection (Rider's own engine; dotnet build never runs it)]",
            "",
            "FAIL  0 errors, 2 warnings from Rider; the build was not run (--rider-only)",
            ""), gate.Output);

        // JSON names the option that kept the build engine from running, in place of a result, counts and a time.
        using var json = JsonDocument.Parse((await RunAsync(engines, "--rider-only", "--json", "-c", "Release")).Output);
        var data = json.RootElement.GetProperty("data");
        Assert.AreEqual(("fail", 0, 2), (data.GetProperty("verdict").GetString(), data.GetProperty("errors").GetInt32(), data.GetProperty("warnings").GetInt32()));
        Assert.AreEqual("""{"sdkVersion":"11.0.101","globalJson":"global.json","pinnedSdkVersion":"11.0.101","configuration":"Release","targets":["App.slnx"],"notRun":"--rider-only"}""",
            data.GetProperty("build").GetRawText());
        Assert.AreEqual("""{"total":0,"restore":0,"buildInPlace":0,"rider":0}""", data.GetProperty("seconds").GetRawText());
        Assert.AreEqual(2, data.GetProperty("rider").GetProperty("warnings").GetInt32());
        var findings = data.GetProperty("findings").EnumerateArray().ToArray();
        Assert.HasCount(3, findings);
        foreach (var finding in findings)
        {
            Assert.AreEqual("Rider only", finding.GetProperty("where").GetString());
            Assert.IsFalse(finding.TryGetProperty("note", out _));
        }
        Assert.IsFalse(engines.Requests.Any(Engines.IsRebuild));

        // Without the option the two objects are what they were: a result, counts and the rebuild's time.
        using var both = JsonDocument.Parse((await RunAsync(engines, "--json", "-c", "Release")).Output);
        Assert.AreEqual("""{"sdkVersion":"11.0.101","globalJson":"global.json","pinnedSdkVersion":"11.0.101","configuration":"Release","succeeded":true,"errors":0,"warnings":1,"targets":["App.slnx"]}""",
            both.RootElement.GetProperty("data").GetProperty("build").GetRawText());
        Assert.AreEqual("""{"total":0,"restore":0,"buildInPlace":0,"build":0,"rider":0}""", both.RootElement.GetProperty("data").GetProperty("seconds").GetRawText());
        Assert.HasCount(1, engines.Requests.Where(Engines.IsRebuild));

        // With --files the projects of the named files are built in place, jb gets the files, and nothing is rebuilt.
        var scoped = new Engines(context) { Sarif = engines.Sarif };
        var named = await RunAsync(scoped, "--rider-only", "--files", "src/App/A.cs");
        Assert.AreEqual(1, named.Exit);
        Assert.AreEqual(Path.Combine(scoped.Root, "src", "App", "App.csproj"), scoped.Requests.Single(Engines.IsBuildInPlace).Arguments[1]);
        Assert.Contains("--include=src/App/A.cs", scoped.Inspect.Arguments.ToArray());
        Assert.IsFalse(scoped.Requests.Any(Engines.IsRebuild));
        Assert.Contains("\n  files              src/App/A.cs  ·  built: src/App/App.csproj\n", named.Output);
        Assert.DoesNotContain("src/Lib/C.cs", named.Output);
        Assert.EndsWith("\nFAIL  0 errors, 1 warning from Rider; the build was not run (--rider-only)\n", named.Output);
    }

    [TestMethod]
    public async Task RiderOnly_ProjectsOneEngineJudges_AreReadFromTheBuildInPlaceAsWithoutIt()
    {
        // The solution lists Demo but does not build it, and its build compiles Lib, which it does not list.
        Engines Solution()
        {
            var engines = new Engines(context);
            engines.Write("App.slnx", """<Solution><Project Path="src/App/App.csproj" /><Project Path="samples/Demo/Demo.csproj"><Build Project="false" /></Project></Solution>""");
            engines.Write("samples/Demo/Demo.csproj", "<Project />");
            engines.Started = _ => ["src/App/App.csproj", "src/Lib/Lib.csproj"];
            return engines;
        }
        var engines = Solution();
        var result = await RunAsync(engines, "--rider-only", "--gate", "-c", "Release");

        Assert.AreEqual(0, result.Exit);
        Assert.Contains("--exclude=samples/Demo/**", engines.Inspect.Arguments.ToArray());
        Assert.Contains("\n  Neither engine judged samples/Demo/Demo.csproj: the solution's build skips it", result.Output);
        Assert.Contains("\n  Rider never inspects src/Lib/Lib.csproj: the build compiles it, but the solution does not list it", result.Output);
        // jb reads Lib in Release, which the solution's build does not compile it in: it is built in place in that one, too.
        CollectionAssert.AreEqual(new[] { Path.Combine(engines.Root, "App.slnx"), Path.Combine(engines.Root, "src", "Lib", "Lib.csproj") },
            engines.Requests.Where(Engines.IsBuildInPlace).Select(request => request.Arguments[1]).ToArray());
        Assert.IsFalse(engines.Requests.Any(request => Engines.IsRebuild(request) || Engines.IsClean(request)));

        // Built on its own in Release, Lib can stop at a warning that the solution's build, which compiles it in its
        // default configuration, lets pass. That is no failure of the caller's build. As without the option, Lib is
        // then built for jb with warnings left as warnings and removed afterwards, and a note says so.
        var strict = Solution();
        strict.StopsAtAWarning = true;
        strict.StopsOnlyIn = "Lib.csproj";
        var cleaned = await RunAsync(strict, "--rider-only", "--gate", "-c", "Release");
        Assert.AreEqual(0, cleaned.Exit, cleaned.Error);
        Assert.Contains("\n  This command built src/Lib/Lib.csproj in place in Release with warnings left as warnings, for jb to read, and removed those outputs afterwards with `dotnet clean`.\n", cleaned.Output);
        CollectionAssert.AreEqual(new[] { false, false, true }, strict.Requests.Where(Engines.IsBuildInPlace).Select(Engines.LeavesWarnings).ToArray());
        var clean = strict.Requests.Single(Engines.IsClean);
        CollectionAssert.AreEqual(new[] { "clean", Path.Combine(strict.Root, "src", "Lib", "Lib.csproj") }, clean.Arguments.Take(2).ToArray());
        Assert.IsFalse(strict.Requests.Any(Engines.IsRebuild));
    }

    [TestMethod]
    public async Task RiderOnly_ARestoreOrABuildInPlaceThatFails_IsNoResultAndNothingIsBuiltWithWarningsLeftAsWarnings()
    {
        // The option is for a build that has just succeeded, and a build in place that fails says it has not: no
        // result, no second build with warnings left as warnings, nothing to clean, and jb does not start.
        var broken = new Engines(context) { BuildInPlaceExit = 1 };
        var failed = await RunAsync(broken, "--gate", "--rider-only");
        Assert.AreEqual(2, failed.Exit);
        Assert.AreEqual("", failed.Output);
        Assert.Contains("error [build-failed]", failed.Error);
        Assert.Contains("`dotnet build` in place failed (exit 1), so the solution's own build does not succeed here. --rider-only is for a caller whose own build, "
            + "with warnings as errors, has just succeeded, and it leaves no warning a warning to get past a failure: "
            + "run `ref warnings` without --rider-only to list the build's findings.", failed.Error);
        Assert.Contains("the build in place broke", failed.Error);
        Assert.DoesNotContain("PASS", failed.Error);
        CollectionAssert.AreEqual(new[] { false }, broken.Requests.Where(Engines.IsBuildInPlace).Select(Engines.LeavesWarnings).ToArray());
        Assert.IsFalse(broken.Requests.Any(request => Engines.IsRebuild(request) || Engines.IsInspection(request) || Engines.IsClean(request)));
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(Path.Combine(broken.Cache, "runs")));

        using var json = JsonDocument.Parse((await RunAsync(new Engines(context) { BuildInPlaceExit = 1 }, "--rider-only", "--json")).Output);
        Assert.AreEqual(("error", "build-failed"),
            (json.RootElement.GetProperty("kind").GetString(), json.RootElement.GetProperty("data").GetProperty("code").GetString()));

        // A warning that a project treats as an error stops its build in place as well. The run ends at the first
        // project that fails: the default run builds it once more with warnings left as warnings and lists the warning.
        var strict = new Engines(context) { StopsAtAWarning = true, StopsOnlyIn = "App.csproj" };
        var stopped = await RunAsync(strict, "--rider-only", "--files", "src/App/A.cs", "src/Lib/C.cs");
        Assert.AreEqual(2, stopped.Exit);
        Assert.Contains("error [build-failed]", stopped.Error);
        Assert.Contains("error CS0168: The variable 'x' is declared but never used", stopped.Error);
        CollectionAssert.AreEqual(new[] { Path.Combine(strict.Root, "src", "App", "App.csproj") },
            strict.Requests.Where(Engines.IsBuildInPlace).Select(request => request.Arguments[1]).ToArray());
        Assert.IsFalse(strict.Requests.Any(request => Engines.LeavesWarnings(request) || Engines.IsInspection(request) || Engines.IsClean(request)));
        var listed = new Engines(context) { StopsAtAWarning = true, StopsOnlyIn = "App.csproj" };
        Assert.AreEqual(0, (await RunAsync(listed, "--files", "src/App/A.cs", "src/Lib/C.cs")).Exit);
        CollectionAssert.AreEqual(new[] { false, true, false }, listed.Requests.Where(Engines.IsBuildInPlace).Select(Engines.LeavesWarnings).ToArray());

        // The same for the restore, which a build that has just succeeded ran without a failure.
        var unrestored = new Engines(context) { StopsAtAWarning = true };
        var offline = await RunAsync(unrestored, "--rider-only");
        Assert.AreEqual(2, offline.Exit);
        Assert.AreEqual("", offline.Output);
        Assert.Contains("error [restore-failed]", offline.Error);
        Assert.Contains("dotnet restore failed (exit 1), so the solution's own build does not succeed here. --rider-only is for a caller whose own build", offline.Error);
        Assert.Contains("run `ref warnings` without --rider-only to list the build's findings.", offline.Error);
        Assert.Contains("NU1510", offline.Error);
        CollectionAssert.AreEqual(new[] { false }, unrestored.Requests.Where(Engines.IsRestore).Select(Engines.LeavesWarnings).ToArray());
        Assert.IsFalse(unrestored.Requests.Any(request => request.Arguments[0] == "build" || Engines.IsInspection(request)));
    }

    [TestMethod]
    public async Task Help_DescribesTheCommand()
    {
        var help = await Fixtures.RunCliAsync(context, "warnings", "--help");
        Assert.AreEqual(0, help.Exit);
        foreach (var option in new[] { "--files", "--gate", "--all", "--rider-only", "--configuration", "--json" }) Assert.Contains(option, help.Output);
        // What a solution that treats warnings as errors gets, and which cache folder belongs to a checkout.
        var text = string.Join(' ', help.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("A warning is listed as a warning also where the solution treats warnings as errors", text);
        // Which mode prints Rider's suggestions, and what the header says beyond the findings.
        Assert.Contains("Rider's suggestions are listed only with --all; without it, and with --gate, none is printed.", text);
        Assert.Contains("Print only what fails, one finding per line in a fixed order, and no suggestions", text);
        Assert.Contains("Also list Rider's suggestions, which never fail; without it they are not listed. Not with --gate.", text);
        // What --rider-only leaves out, whom it is for, and what a build that fails means with it.
        Assert.Contains("Run Rider's inspections alone, without the rebuild that lists the build's warnings and errors. For a solution whose own build, "
            + "with warnings as errors, has just succeeded; the report says that the build was not run.", text);
        Assert.Contains("With --rider-only the rebuild that lists the build's warnings does not run: the report holds Rider's findings alone and says that the build was not run.", text);
        Assert.Contains("When that restore or build fails, the command exits 2 and builds nothing with warnings left as warnings; run it without --rider-only to list the build's findings.", text);
        Assert.Contains("An ID in a project's NoWarn is hidden from both engines, so no finding has it.", text);
        Assert.Contains("A project that the solution lists but does not build is skipped by jb as well, and one that the build compiles but the "
            + "solution does not list is never inspected by Rider; the header names both.", text);
        Assert.Contains("A compiler error that only Rider reports after a build without an error is most likely a jb defect; it still fails.", text);
        Assert.Contains("The header also gives the wall time of each engine and of the whole run.", text);
        Assert.Contains("the folder <cache>/inspectcode/<jb version>/<solution name>-<hash>", text);
        Assert.Contains("<cache> is the folder that REFTRACE_CACHE names, else ~/Library/Caches/RefTrace (macOS)", text);
        Assert.Contains("<hash> is the first 16 hex digits of the SHA-256 of the solution file's full path", text);
        // The overview keeps one line per command.
        var overview = (await Fixtures.RunCliAsync(context, "help")).Output;
        Assert.Contains("warnings [<solution>]       List the warnings and errors of the build and of Rider, each with the engine that reports it.\n", overview.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("REFTRACE_CACHE", overview);
    }

    private sealed class SignalingWriter(Action<string> onLine) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value is not null) onLine(value);
        }

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            var text = buffer.ToString();
            var task = base.WriteLineAsync(buffer, cancellationToken);
            onLine(text);
            return task;
        }
    }

    [TestMethod]
    public async Task CacheLock_RebuildFailureCancelsWaitImmediately_AndTimeoutReportsDedicatedCode()
    {
        var waitingObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var progress = new SignalingWriter(line =>
        {
            if (line.Contains("waiting for another run to release the inspection cache lock", StringComparison.Ordinal))
                waitingObserved.TrySetResult();
        });
        var failing = new Engines(context)
        {
            BuildExit = 1,
            Progress = progress,
            BeforeRebuild = token => waitingObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), token),
            BuildConsole = "MSBUILD : error MSB1009: Project file does not exist.\n"
        };
        var target = Path.Combine(failing.Root, "App.slnx");
        using (var holder = await RuleInputs.AcquireCacheFolderAsync(failing.Cache, "2026.3.2", target, "other", TimeSpan.FromSeconds(5), cancellationToken: context.CancellationToken, timeProvider: failing.Host.Time))
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            var result = await RunAsync(failing);
            started.Stop();
            Assert.AreEqual(2, result.Exit);
            Assert.Contains("waiting for another run to release the inspection cache lock", progress.ToString());
            Assert.Contains("error [build-failed]", result.Error);
            Assert.Contains("MSB1009", result.Error);
            Assert.IsLessThan(10_000, started.ElapsedMilliseconds, "Rebuild failure must cancel cache lock wait immediately instead of waiting for lock expiry.");
            _ = holder.Folder;
        }

        var timedOut = new Engines(context) { CacheLockTimeout = TimeSpan.FromMilliseconds(150), Time = TimeProvider.System };
        var target2 = Path.Combine(timedOut.Root, "App.slnx");
        using (var holder = await RuleInputs.AcquireCacheFolderAsync(timedOut.Cache, "2026.3.2", target2, "other", TimeSpan.FromSeconds(5), cancellationToken: context.CancellationToken, timeProvider: timedOut.Host.Time))
        {
            var result = await RunAsync(timedOut);
            Assert.AreEqual(2, result.Exit);
            Assert.Contains("waiting for another run to release the inspection cache lock", result.Error);
            Assert.Contains("error [cache-lock-timeout]", result.Error);
            _ = holder.Folder;
        }
    }

    [TestMethod]
    public async Task Files_ResolveAgainstSolutionRootWhenCurrentDirectoryIsOutside_AndRejectDirectories()
    {
        var engines = new Engines(context);
        var outsideCwd = PathSpelling.RealPath(Directory.CreateDirectory(
            Path.Combine(context.TestTempDirectory!, "outside-cwd-" + Guid.NewGuid().ToString("N"))).FullName);
        await using var output = new StringWriter();
        await using var error = new StringWriter();

        var exit = await CliApplication.RunAsync(["warnings", engines.Root, "--files", "src/App/A.cs"],
            output, error, packageSource: null, context.CancellationToken, engines.Host with { CurrentDirectory = outsideCwd });

        Assert.AreEqual(0, exit, error.ToString() + output);
        Assert.Contains("--include=src/App/A.cs", engines.Inspect.Arguments.ToArray());

        var dirResult = await RunAsync(engines, "--files", "src/App");
        Assert.AreEqual(2, dirResult.Exit);
        Assert.Contains("error [invalid-argument]", dirResult.Error);
        Assert.Contains("is a directory, not a file", dirResult.Error);

        // When a relative path exists under both CWD (inside root) and root, CWD wins.
        var cwdEngines = new Engines(context);
        cwdEngines.Write("Same.cs", "");
        cwdEngines.Write("src/App/Same.cs", "");
        await using var cwdOut = new StringWriter();
        await using var cwdErr = new StringWriter();
        var cwdExit = await CliApplication.RunAsync(["warnings", cwdEngines.Root, "--files", "Same.cs"],
            cwdOut, cwdErr, packageSource: null, context.CancellationToken, cwdEngines.Host with { CurrentDirectory = Path.Combine(cwdEngines.Root, "src", "App") });
        Assert.AreEqual(0, cwdExit, cwdErr.ToString() + cwdOut);
        Assert.Contains("--include=src/App/Same.cs", cwdEngines.Inspect.Arguments.ToArray());
    }

    [TestMethod]
    public async Task SdkRollForward_IsShownInHeaderWithoutContradictionOrDuplicateNote()
    {
        var engines = new Engines(context);
        engines.Write("global.json", """{ "sdk": { "version": "11.0.100", "rollForward": "latestPatch" } }""");

        var result = await RunAsync(engines);

        Assert.AreEqual(0, result.Exit, result.Error + result.Output);
        Assert.Contains("dotnet build       0 errors, 0 warnings  (SDK 11.0.101 (global.json pins 11.0.100), build succeeded, 0.0 s)", result.Output);
        Assert.DoesNotContain("pinned by global.json", result.Output);
        Assert.DoesNotContain("dotnet selected 11.0.101", result.Output);
    }
}
