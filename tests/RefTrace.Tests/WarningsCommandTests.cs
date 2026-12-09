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
        public Func<string, string> BuildOutput { get; set; } = _ => "";
        public int BuildExit { get; set; }
        public string? Sarif { get; set; } = WarningsParityTests.Sarif();
        public int InspectExit { get; set; }
        public string InspectOutput { get; set; } = "";
        public bool JbMissing { get; set; }
        public ConcurrentQueue<ProcessRequest> Requests { get; } = [];
        public ConcurrentQueue<string> ArtifactFolders { get; } = [];

        public string Write(string name, string text)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        public WarningsHost Host => new() { Run = RunAsync, CacheDirectory = Cache, RiderApps = [], CurrentDirectory = Root };

        public ProcessRequest Build => Requests.Single(request => request.Arguments[0] == "build");
        public ProcessRequest Inspect => Requests.Single(request => request.Arguments.Contains("inspectcode"));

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
                    data = Manifest is null ? [] : new[] { new { packageId = "jetbrains.resharper.globaltools", version = "2026.3.1", commands = new[] { "jb" }, manifest = Manifest } }
                }), "");
            if (request.Executable == "dotnet" && arguments[0] == "build")
            {
                var artifacts = arguments.Single(argument => argument.StartsWith("-p:ArtifactsPath=", StringComparison.Ordinal))["-p:ArtifactsPath=".Length..];
                ArtifactFolders.Enqueue(artifacts);
                Assert.IsTrue(Directory.Exists(artifacts), "the build's own folder exists while it runs");
                return new(BuildExit, BuildOutput(arguments[1]), "");
            }
            Assert.IsTrue(arguments.Contains("inspectcode"), string.Join(' ', arguments));
            if (JbMissing) throw new System.ComponentModel.Win32Exception(2, "No such file or directory");
            var output = arguments.Single(argument => argument.StartsWith("--output=", StringComparison.Ordinal))["--output=".Length..];
            if (Sarif is not null) await File.WriteAllTextAsync(output, Sarif, token);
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

    private static string Located(Engines engines, string file, int line, string diagnostic, string project = "src/App/App.csproj")
        => $"{Path.Combine(engines.Root, file)}({line},9): {diagnostic} [{Path.Combine(engines.Root, project)}]\n";

    [TestMethod]
    public async Task NoFindings_PassWithExitZeroAndNameTheVersionsAndSettings()
    {
        var engines = new Engines(context);
        var result = await RunAsync(engines);

        Assert.AreEqual(0, result.Exit);
        Assert.AreEqual("", result.Error);
        Assert.Contains($"ref warnings  {Path.GetFileName(engines.Root)}/App.slnx", result.Output);
        Assert.Contains("dotnet build       0 errors, 0 warnings  (SDK 11.0.101, pinned by global.json, build succeeded)", result.Output);
        Assert.Contains("Rider inspections  0 errors, 0 warnings  (JetBrains Inspect Code 2026.3.1, jb 2026.3.1 pinned in dotnet-tools.json)", result.Output);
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
        Assert.AreEqual(engines.Root, build.Directory);
        Assert.AreEqual("en", build.Environment["DOTNET_CLI_UI_LANGUAGE"]);

        var inspect = engines.Inspect;
        // The jb of the tool manifest, not whatever the machine has installed.
        Assert.AreEqual("dotnet", inspect.Executable);
        CollectionAssert.AreEqual(new[] { "tool", "run", "jb", "--", "inspectcode", target }, inspect.Arguments.Take(6).ToArray());
        CollectionAssert.IsSubsetOf(new[]
        {
            "--no-build", "--no-updates", "--swea", "--severity=WARNING", "--format=Sarif", "--dotnetcoresdk=11.0.101",
            "--disable-settings-layers=GlobalAll;GlobalPerProduct;SolutionPersonal;ProjectPersonal", "--properties=Configuration=Release",
            "--caches-home=" + Path.Combine(engines.Cache, "inspectcode", "2026.3.1")
        }, inspect.Arguments.ToArray());
        Assert.IsFalse(inspect.Arguments.Any(argument => argument.StartsWith("--include", StringComparison.Ordinal)));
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
            + $"{Path.Combine(engines.Root, "src/App/App.csproj")} : warning NU1603: App depends on X [{project}]\n";
        engines.Sarif = WarningsParityTests.Sarif(
            ("RedundantUsingDirective", "warning", "src/App/Sub/B.cs", 1, "Using directive is not required by the code"),
            ("RedundantUsingDirective", "warning", "src/App/A.cs", 1, "Using directive is not required by the code"));
        // Relative to the current folder, or absolute.
        var result = await RunAsync(engines, "--files", "src/App/Sub/B.cs", Path.Combine(engines.Root, "src", "Lib", "C.cs"));

        Assert.AreEqual(1, result.Exit);
        Assert.Contains("--include=src/App/Sub/B.cs;src/Lib/C.cs", engines.Inspect.Arguments.ToArray());
        // The build compiles the project above each file instead of the solution.
        CollectionAssert.AreEquivalent(new[] { Path.Combine(engines.Root, "src", "App", "App.csproj"), Path.Combine(engines.Root, "src", "Lib", "Lib.csproj") },
            engines.Requests.Where(request => request.Arguments[0] == "build").Select(request => request.Arguments[1]).ToArray());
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
        Assert.Contains("Rider can't resolve 1 name the build compiles", result.Output);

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
        Assert.IsFalse(engines.Requests.Any(request => request.Arguments[0] == "build" || request.Arguments.Contains("inspectcode")));

        // Without --gate the global jb runs, and the report says so.
        var global = await RunAsync(engines);
        Assert.AreEqual(0, global.Exit);
        Assert.AreEqual("jb", engines.Inspect.Executable);
        Assert.AreEqual("inspectcode", engines.Inspect.Arguments[0]);
        Assert.Contains("--caches-home=" + Path.Combine(engines.Cache, "inspectcode", "global"), engines.Inspect.Arguments.ToArray());
        Assert.Contains("(JetBrains Inspect Code 2026.3.1, global jb)", global.Output);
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
        Assert.Contains("MSB1009", await Failure(engines => { engines.BuildExit = 1; engines.BuildOutput = _ => "MSBUILD : something broke MSB1009\n"; }, "build-failed"));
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
        Assert.Contains("dotnet build       1 error, 0 warnings  (SDK 11.0.101, pinned by global.json, build failed)", result.Output);
        Assert.Contains("error    CS0103 (1)  ·  C# compiler", result.Output);
        Assert.Contains("src/App/A.cs:3  build + Rider  Cannot resolve symbol 'y'", result.Output);
        Assert.Contains("A failed build may stop before every analyzer ran", result.Output);
        Assert.DoesNotContain("Rider can't resolve", result.Output);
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
        Assert.AreEqual(("tool-manifest", "dotnet-tools.json", "2026.3.1", "2026.3.1"),
            (rider.GetProperty("origin").GetString(), rider.GetProperty("manifest").GetString(), rider.GetProperty("pinnedVersion").GetString(), rider.GetProperty("version").GetString()));
        Assert.AreEqual(4, rider.GetProperty("disabledSettingsLayers").GetArrayLength());
        var notes = string.Join('\n', data.GetProperty("notes").EnumerateArray().Select(note => note.GetString()));
        Assert.Contains("global.json pins SDK 11.0.100; dotnet selected 11.0.101.", notes);
        Assert.Contains("Local constants", notes);
        var findings = data.GetProperty("findings").EnumerateArray().ToArray();
        Assert.HasCount(2, findings);
        Assert.AreEqual(("warning", "CS0168", "src/App/A.cs", 5, "build only", "C# compiler", 1),
            (findings[0].GetProperty("level").GetString(), findings[0].GetProperty("code").GetString(), findings[0].GetProperty("path").GetString(),
                findings[0].GetProperty("line").GetInt32(), findings[0].GetProperty("where").GetString(), findings[0].GetProperty("source").GetString(), findings[0].GetProperty("count").GetInt32()));
        Assert.IsFalse(findings[0].TryGetProperty("note", out _));
        Assert.AreEqual(("InconsistentNaming", "Rider only", 2, "ConstraintViolation"),
            (findings[1].GetProperty("code").GetString(), findings[1].GetProperty("where").GetString(), findings[1].GetProperty("count").GetInt32(), findings[1].GetProperty("riderCategory").GetString()));
        Assert.EndsWith("/InconsistentNaming.html", findings[1].GetProperty("help").GetString()!);
    }

    [TestMethod]
    public async Task RiderInstalledInAnotherVersion_IsNamedOutsideTheGate()
    {
        var engines = new Engines(context);
        var app = Path.Combine(engines.Root, ".cache", "Rider.app");
        engines.Write(".cache/Rider.app/Contents/Info.plist", "<plist><dict><key>CFBundleShortVersionString</key><string>2026.3.2</string></dict></plist>");
        async Task<string> Output(params string[] arguments)
        {
            await using var output = new StringWriter();
            await CliApplication.RunAsync(["warnings", .. arguments], output, TextWriter.Null, packageSource: null, context.CancellationToken, engines.Host with { RiderApps = [app] });
            return output.ToString();
        }

        Assert.Contains("jb 2026.3.1 is older than Rider 2026.3.2, so Rider can show findings that this report doesn't: dotnet tool update JetBrains.ReSharper.GlobalTools --version 2026.3.2", await Output());
        // Which Rider a machine has is no property of the commit.
        Assert.DoesNotContain("Rider 2026.3.2", await Output("--gate"));
    }

    [TestMethod]
    public async Task Help_DescribesTheCommand()
    {
        var help = await Fixtures.RunCliAsync(context, "warnings", "--help");
        Assert.AreEqual(0, help.Exit);
        foreach (var option in new[] { "--files", "--gate", "--all", "--configuration", "--json" }) Assert.Contains(option, help.Output);
        Assert.Contains("warnings [<solution>]", (await Fixtures.RunCliAsync(context, "help")).Output);
    }
}
