using System.Collections.Concurrent;
using System.Text.Json;
using RefTrace.Build;
using RefTrace.Core;

namespace RefTrace.Tests;

// The key that says whether jb's cache still belongs to the rules of a solution, and what NoWarn hides.
[TestClass]
public sealed class RuleInputsTests(TestContext context)
{
    private sealed class Solution
    {
        public Solution(TestContext context)
        {
            Root = PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "rules-" + Guid.NewGuid().ToString("N"), "repo")).FullName);
            Target = Write("App.slnx", """<Solution><Folder Name="/src/"><Project Path="src/App/App.csproj" /></Folder><Project Path="web/web.esproj" /></Solution>""");
            Write("src/App/App.csproj", "<Project />");
        }

        public string Root { get; }
        public string Target { get; set; }
        // What MSBuild answers for a project: its target framework, or several, and the rule files it names.
        public string TargetFramework { get; set; } = "net11.0";
        public string TargetFrameworks { get; set; } = "";
        public List<string> Items { get; } = [];
        public string? AssetsFile { get; set; }
        public bool EvaluationFails { get; set; }
        // The NoWarn MSBuild evaluates: by target framework for a project that has several, by the project
        // file's name, or under "" for every other evaluation.
        public Dictionary<string, string> NoWarn { get; } = new(StringComparer.Ordinal) { [""] = "1701;1702" };
        public ConcurrentQueue<IReadOnlyList<string>> Evaluations { get; } = [];

        public string Write(string name, string text)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        public async Task<string> KeyAsync(string? configuration = null) => (await ReadAsync(configuration)).Key;

        public Task<RuleInputState> ReadAsync(string? configuration = null) => RuleInputs.ReadAsync(Target, Root, configuration, (executable, arguments, _) =>
        {
            Assert.AreEqual("dotnet", executable);
            Evaluations.Enqueue(arguments);
            if (EvaluationFails) return Task.FromResult(new ProcessResult(1, "", "error MSB4025: The project file could not be loaded."));
            var framework = arguments.SingleOrDefault(argument => argument.StartsWith("-p:TargetFramework=", StringComparison.Ordinal))?["-p:TargetFramework=".Length..];
            return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(new
            {
                Properties = new
                {
                    ProjectAssetsFile = AssetsFile ?? "", TargetFramework = framework ?? TargetFramework, TargetFrameworks,
                    NoWarn = NoWarn.GetValueOrDefault(framework ?? Path.GetFileName(arguments[1]), NoWarn[""])
                },
                Items = new { EditorConfigFiles = Items.Select(path => new { Identity = path, FullPath = path }), GlobalAnalyzerConfigFiles = new[] { new { Identity = "/.globalconfig", FullPath = "/.globalconfig" } } }
            }), ""));
        });
    }

    [TestMethod]
    public async Task Key_ChangesWithEveryFileThatDecidesWhatTheEnginesReport()
    {
        var solution = new Solution(context);
        var key = await solution.KeyAsync();
        Assert.AreEqual(key, await solution.KeyAsync());
        Assert.AreEqual(64, key.Length);

        async Task Changes(string what, Action change)
        {
            change();
            var next = await solution.KeyAsync();
            Assert.AreNotEqual(key, next, what);
            key = next;
        }

        await Changes("a rule file appears", () => solution.Write(".editorconfig", "root = true\n"));
        await Changes("a rule changes", () => solution.Write(".editorconfig", "root = true\n[*.cs]\ndotnet_diagnostic.CA1822.severity = none\n"));
        await Changes("a rule file below the solution's folder", () => solution.Write("src/App/.editorconfig", "[*.cs]\n"));
        await Changes("a global AnalyzerConfig file", () => solution.Write("src/.globalconfig", "is_global = true\n"));
        await Changes("Rider's team-shared settings", () => solution.Write("App.sln.DotSettings", "<wpf:ResourceDictionary />"));
        await Changes("a project file", () => solution.Write("src/App/App.csproj", "<Project><PropertyGroup><NoWarn>CA1822</NoWarn></PropertyGroup></Project>"));
        await Changes("package versions", () => solution.Write("Directory.Packages.props", "<Project />"));
        await Changes("the SDK and MSBuild SDK versions", () => solution.Write("global.json", "{}"));
        await Changes("a rule file above the solution's folder", () => File.WriteAllText(Path.Combine(Path.GetDirectoryName(solution.Root)!, ".editorconfig"), "[*.cs]\n"));
        // A package or an SDK hands its rule files to the compiler from its own folder, outside the repository.
        var packaged = Path.Combine(Path.GetDirectoryName(solution.Root)!, "packages", "rules.editorconfig");
        Directory.CreateDirectory(Path.GetDirectoryName(packaged)!);
        await File.WriteAllTextAsync(packaged, "is_global = true\n", context.CancellationToken);
        await Changes("a rule file MSBuild names", () => solution.Items.Add(packaged));
        await Changes("its content", () => File.WriteAllText(packaged, "is_global = true\nglobal_level = -1\n"));
        var assets = solution.Write("obj/project.assets.json", """{"libraries": {"Meziantou.Analyzer/3.0.317": {}}}""");
        await Changes("the restore appears", () => solution.AssetsFile = assets);
        await Changes("an analyzer package's resolved version", () => solution.Write("obj/project.assets.json", """{"libraries": {"Meziantou.Analyzer/3.0.318": {}}}"""));

        // What is no rule leaves the key alone: source files, build output and personal settings.
        solution.Write("src/App/A.cs", "class A;");
        solution.Write("src/App/bin/Debug/App.props", "<Project />");
        solution.Write("src/App/obj/App.csproj.nuget.g.targets", "<Project />");
        solution.Write("App.sln.DotSettings.user", "<wpf:ResourceDictionary />");
        Assert.AreEqual(key, await solution.KeyAsync());
    }

    [TestMethod]
    public async Task Key_ChangesWithConfigurationAndEvaluatedNoWarn()
    {
        var solution = new Solution(context);
        var debugKey = await solution.KeyAsync("Debug");
        var releaseKey = await solution.KeyAsync("Release");
        Assert.AreNotEqual(debugKey, releaseKey, "Different configurations must not share one InspectCode cache key.");

        solution.NoWarn[""] = "1701;1702;CA1000";
        var withNoWarnKey = await solution.KeyAsync("Release");
        Assert.AreNotEqual(releaseKey, withNoWarnKey, "Changed evaluated NoWarn must invalidate the InspectCode cache key.");
    }

    [TestMethod]
    public async Task Evaluation_AsksEachDotNetProjectAndEachTargetFrameworkOfAMultiTargetedOne()
    {
        var solution = new Solution(context);
        await solution.KeyAsync("Release");
        var evaluation = solution.Evaluations.Single();
        CollectionAssert.AreEqual(new[] { "msbuild", Path.Combine(solution.Root, "src", "App", "App.csproj") }, evaluation.Take(2).ToArray());
        CollectionAssert.IsSubsetOf(new[] { "-getItem:EditorConfigFiles", "-getItem:GlobalAnalyzerConfigFiles", "-getProperty:ProjectAssetsFile", "-getProperty:NoWarn", "-p:Configuration=Release" }, evaluation.ToArray());

        solution.Evaluations.Clear();
        (solution.TargetFramework, solution.TargetFrameworks) = ("", "net10.0; net11.0");
        await solution.KeyAsync();
        CollectionAssert.AreEquivalent(new[] { "", "-p:TargetFramework=net10.0", "-p:TargetFramework=net11.0" },
            solution.Evaluations.Select(arguments => arguments.SingleOrDefault(argument => argument.StartsWith("-p:TargetFramework=", StringComparison.Ordinal)) ?? "").ToArray());

        // An old-style solution file lists its projects as text; a solution folder is none.
        solution.Evaluations.Clear();
        solution.Write("lib/Lib.fsproj", "<Project />");
        solution.Target = solution.Write("App.sln", """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "src", "src", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "App", "src\App\App.csproj", "{22222222-2222-2222-2222-222222222222}"
            EndProject
            Project("{F2A71F9B-5D33-465A-A702-920D77279786}") = "Lib", "lib\Lib.fsproj", "{33333333-3333-3333-3333-333333333333}"
            EndProject
            Project("{54A90642-561A-4BB1-A94E-469ADEE60C69}") = "web", "web\web.esproj", "{44444444-4444-4444-4444-444444444444}"
            EndProject
            """);
        CollectionAssert.AreEqual(new[] { Path.Combine(solution.Root, "lib", "Lib.fsproj"), Path.Combine(solution.Root, "src", "App", "App.csproj") }, ProjectInputs.FindProjects(solution.Target).ToArray());

        solution.EvaluationFails = true;
        var failed = await Assert.ThrowsExactlyAsync<InspectionException>(() => solution.KeyAsync());
        Assert.AreEqual("evaluation-failed", failed.Code);
        Assert.Contains("MSB4025", failed.Message);
    }

    [TestMethod]
    public async Task NoWarn_NamesWhatEachProjectHidesBeyondTheSdksOwnEntries()
    {
        static string[] Shown(RuleInputState state)
            => [.. state.NoWarn.Select(id => $"{id.Id} | {string.Join(", ", id.Projects.Select(project => project.Frameworks is null ? project.Path : $"{project.Path} for {string.Join("+", project.Frameworks)}"))} | {string.Join(", ", id.NamedIn)}")];

        // What the SDK sets when a project sets nothing (Microsoft.NET.Sdk.CSharp.props of SDK 11.0.101) hides nothing worth a word.
        var solution = new Solution(context);
        var state = await solution.ReadAsync();
        Assert.IsEmpty(state.NoWarn);
        CollectionAssert.AreEqual(new[] { Path.Combine(solution.Root, "src", "App", "App.csproj") }, state.Projects.ToArray());

        // A project that hides an ID for one of its target frameworks says for which one: its findings for the
        // other are still listed. IDs are read in any case, between semicolons, commas and spaces, and a bare
        // number is a warning of the project's compiler.
        (solution.TargetFramework, solution.TargetFrameworks) = ("", "net10.0;net11.0");
        solution.NoWarn[""] = "1701;1702;cs1591";
        solution.NoWarn["net11.0"] = "1701;1702;cs1591, cs618 ;;NU1701;IL2121";
        solution.Write("src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <NoWarn>$(NoWarn);CS1591</NoWarn>
                <NoWarn Condition="'$(TargetFramework)' == 'net11.0'">$(NoWarn), 0618 ;;$(Hidden)</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Old.Package"><NoWarn>NU1701</NoWarn></PackageReference>
              </ItemGroup>
            </Project>
            """);
        // A file above the solution's folder that MSBuild finds by its name counts; a source file never does.
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(solution.Root)!, "Directory.Build.props"),
            "<Project><PropertyGroup><Hidden>NU1701</Hidden><NoWarn>$(NoWarn);cs1591</NoWarn></PropertyGroup></Project>", context.CancellationToken);
        solution.Write("src/App/NoWarn.cs", "// <NoWarn>NU1701</NoWarn>");
        solution.Write("src/App/Broken.targets", "<Project><NoWarn>NU1701</NoWarn>");
        CollectionAssert.AreEqual(new[]
        {
            "CS0618 | src/App/App.csproj for net11.0 | src/App/App.csproj",
            "CS1591 | src/App/App.csproj | ../Directory.Build.props, src/App/App.csproj",
            // Set through another property: no NoWarn property names it, and the report says only that. The
            // NoWarn of one PackageReference is no such property.
            "NU1701 | src/App/App.csproj for net11.0 | "
        }, Shown(await solution.ReadAsync()));

        // Visual Basic and F# number their own warnings.
        solution.Write("lib/Lib.fsproj", "<Project />");
        solution.Write("lib/Old.vbproj", "<Project><PropertyGroup><NoWarn>41999,42016;42353</NoWarn></PropertyGroup></Project>");
        solution.Target = solution.Write("App.sln", """
            Project("{F2A71F9B-5D33-465A-A702-920D77279786}") = "Lib", "lib\Lib.fsproj", "{33333333-3333-3333-3333-333333333333}"
            EndProject
            Project("{F184B08F-C81C-45F6-A57F-5ABD9991F28F}") = "Old", "lib\Old.vbproj", "{55555555-5555-5555-5555-555555555555}"
            EndProject
            """);
        (solution.TargetFramework, solution.TargetFrameworks) = ("net11.0", "");
        // 41999 and 42016 are two of the ten that Microsoft.NET.Sdk.VisualBasic.props sets.
        solution.NoWarn["Old.vbproj"] = "41999,42016;42353";
        solution.NoWarn["Lib.fsproj"] = "25;FS0064";
        CollectionAssert.AreEqual(new[] { "BC42353 | lib/Old.vbproj | lib/Old.vbproj", "FS0025 | lib/Lib.fsproj | ", "FS0064 | lib/Lib.fsproj | " },
            Shown(await solution.ReadAsync()));
    }

    [TestMethod]
    public void CacheFolder_IsEmptiedWhenItBelongsToOtherRules()
    {
        var cache = Path.Combine(context.TestTempDirectory!, "cache-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(cache, "repo", "App.slnx");
        var folder = RuleInputs.CacheFolder(cache, "2026.3.1", target, "first");
        // The name that `ref help warnings` and the README give, so that the folder of one checkout can be told from
        // another's: the solution's name and the first 16 hex digits of the SHA-256 of its full path.
        Assert.AreEqual(Path.Combine(cache, "inspectcode", "2026.3.1",
            "App-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(target)))[..16]), folder);
        Assert.IsTrue(File.Exists(folder + ".rules"));
        File.WriteAllText(Path.Combine(folder, "kept"), "");

        Assert.AreEqual(folder, RuleInputs.CacheFolder(cache, "2026.3.1", target, "first"));
        Assert.IsTrue(File.Exists(Path.Combine(folder, "kept")));
        // Another solution and another jb have folders of their own.
        Assert.AreNotEqual(folder, RuleInputs.CacheFolder(cache, "2026.3.1", Path.Combine(cache, "other", "App.slnx"), "first"));
        Assert.AreNotEqual(folder, RuleInputs.CacheFolder(cache, "global", target, "first"));
        Assert.IsTrue(File.Exists(Path.Combine(folder, "kept")));

        Assert.AreEqual(folder, RuleInputs.CacheFolder(cache, "2026.3.1", target, "second"));
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(folder));
        // A folder whose rules nobody recorded is not trusted either.
        File.WriteAllText(Path.Combine(folder, "kept"), "");
        File.Delete(folder + ".rules");
        RuleInputs.CacheFolder(cache, "2026.3.1", target, "second");
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(folder));
    }

    [TestMethod]
    public async Task AcquireCacheFolder_HoldsExclusiveLockUntilLeaseDisposed()
    {
        var cache = Path.Combine(context.TestTempDirectory!, "cache-lock-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(cache, "repo", "App.slnx");
        using var secondStarted = new ManualResetEventSlim(false);

        Task<bool> secondTask;
        using (var lease = await RuleInputs.AcquireCacheFolderAsync(cache, "2026.3.2", target, "first", TimeSpan.FromSeconds(5), cancellationToken: context.CancellationToken))
        {
            var sentinel = Path.Combine(lease.Folder, "in-use");
            await File.WriteAllTextAsync(sentinel, "active", context.CancellationToken);

            secondTask = Task.Run(() =>
            {
                secondStarted.Set();
                using var secondLease = RuleInputs.AcquireCacheFolder(cache, "2026.3.2", target, "second", TimeSpan.FromSeconds(5), cancellationToken: context.CancellationToken);
                return File.Exists(sentinel);
            }, context.CancellationToken);

            Assert.IsTrue(secondStarted.Wait(TimeSpan.FromSeconds(2), context.CancellationToken));
            await Task.Delay(120, context.CancellationToken);
            // While the first lease is held, the second run must still be waiting and the sentinel must remain intact.
            Assert.IsFalse(secondTask.IsCompleted);
            Assert.IsTrue(File.Exists(sentinel));
        }

        var sentinelSurvivedAfterSecondAcquired = await secondTask;
        Assert.IsFalse(sentinelSurvivedAfterSecondAcquired, "Once released, the second run acquires the lock and cleans the stale cache.");
    }

    [TestMethod]
    public async Task AcquireCacheFolderAsync_AnnouncesWaitAndThrowsCacheLockTimeoutOnExpiry()
    {
        var cache = Path.Combine(context.TestTempDirectory!, "cache-timeout-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(cache, "repo", "App.slnx");
        using var holder = await RuleInputs.AcquireCacheFolderAsync(cache, "2026.3.2", target, "first", TimeSpan.FromSeconds(5), cancellationToken: context.CancellationToken);
        await using var progress = new StringWriter();

        var error = await Assert.ThrowsExactlyAsync<RefTrace.Core.InspectionException>(() =>
            RuleInputs.AcquireCacheFolderAsync(cache, "2026.3.2", target, "second",
                lockTimeout: TimeSpan.FromMilliseconds(120), progress: progress, cancellationToken: context.CancellationToken));

        Assert.AreEqual("cache-lock-timeout", error.Code);
        Assert.Contains("waiting for another run to release the inspection cache lock", progress.ToString());
    }

    [TestMethod]
    public async Task AcquireCacheLockAsync_NonLockIOExceptionFailsImmediatelyWithoutWaiting()
    {
        var missing = Path.Combine(context.TestTempDirectory!, "nonexistent-" + Guid.NewGuid().ToString("N"), "app.lock");
        await using var progress = new StringWriter();
        var started = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsExactlyAsync<DirectoryNotFoundException>(() =>
            RuleInputs.AcquireCacheLockAsync(missing, TimeSpan.FromHours(1), progress, context.CancellationToken));

        started.Stop();
        Assert.IsLessThan(5_000, started.ElapsedMilliseconds, "Non-lock IO failures must propagate immediately.");
        Assert.AreEqual("", progress.ToString());
    }

    [TestMethod]
    [Timeout(10000, CooperativeCancellation = true)]
    public async Task AcquireCacheLock_AndAsync_UseInjectedTimeProviderForDeadline()
    {
        var lockPath = Path.Combine(context.TestTempDirectory!, "injected-" + Guid.NewGuid().ToString("N") + ".lock");
        await using var holder = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var syncClock = new AdvancingTimestampProvider(step: TimeSpan.FromSeconds(10));
        await using var syncProgress = new StringWriter();
        var syncError = Assert.ThrowsExactly<RefTrace.Core.InspectionException>(() =>
            RuleInputs.AcquireCacheLock(lockPath, TimeSpan.FromSeconds(5), syncProgress, context.CancellationToken, syncClock));
        Assert.AreEqual("cache-lock-timeout", syncError.Code);
        Assert.Contains("waiting for another run to release the inspection cache lock", syncProgress.ToString());

        var asyncClock = new AdvancingTimestampProvider(step: TimeSpan.FromSeconds(10));
        await using var asyncProgress = new StringWriter();
        var asyncError = await Assert.ThrowsExactlyAsync<RefTrace.Core.InspectionException>(() =>
            RuleInputs.AcquireCacheLockAsync(lockPath, TimeSpan.FromSeconds(5), asyncProgress, context.CancellationToken, asyncClock));
        Assert.AreEqual("cache-lock-timeout", asyncError.Code);
        Assert.Contains("waiting for another run to release the inspection cache lock", asyncProgress.ToString());
        Assert.IsGreaterThan(0, asyncClock.CreateTimerCalls, "AcquireCacheLockAsync must schedule its retry delay through the injected TimeProvider.");
    }

    private sealed class AdvancingTimestampProvider(TimeSpan step) : TimeProvider
    {
        private long _ticks;

        public int CreateTimerCalls { get; private set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            var current = _ticks;
            // First read captures start; second read stays within timeout to emit wait notice; third exceeds it.
            _ticks = current == 0 ? 1 : current + step.Ticks;
            return current;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            CreateTimerCalls++;
            return System.CreateTimer(callback, state, dueTime, period);
        }
    }
}
