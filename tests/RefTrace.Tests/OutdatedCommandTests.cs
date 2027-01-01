using System.Collections.Concurrent;
using System.Text.Json;
using RefTrace.Build;
using RefTrace.Cli;
using RefTrace.Core;

namespace RefTrace.Tests;

// `ref outdated` with dotnet and the .NET release index replaced. It keeps the behaviour of the standalone `why`
// command (docs/prd/agent-diagnostics.md, "Parity: outdated"); the inputs are the ones its tests used, and the
// files under Recorded/outdated, which the real commands printed.
[TestClass]
public sealed class OutdatedCommandTests(TestContext context)
{
    private const string Jb = "jetbrains.resharper.globaltools";
    private static readonly string Recorded = Path.Combine(AppContext.BaseDirectory, "Recorded", "outdated");
    private static readonly string OfflineListing = File.ReadAllText(Path.Combine(Recorded, "list-package.offline.txt"));
    private static readonly string OfflineSearch = File.ReadAllText(Path.Combine(Recorded, "search.offline.json"));

    // A repository on disk, and the answers of dotnet.
    private sealed class Machine
    {
        public Machine(TestContext context, string solutionFolder = "")
        {
            Repository = PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "outdated-" + Guid.NewGuid().ToString("N"))).FullName);
            // The search for tool manifests and global.json stops here, as it does at a clone's top folder.
            Directory.CreateDirectory(Path.Combine(Repository, ".git"));
            Root = Directory.CreateDirectory(Path.Combine(Repository, solutionFolder)).FullName;
            File.WriteAllText(Path.Combine(Root, "App.slnx"), "<Solution />");
            Write("global.json", "{}");
        }

        public string Repository { get; }
        public string Root { get; }
        // Package ID in lower case and the versions the package source lists; a missing ID is on no source.
        public Dictionary<string, string[]> Versions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string[]> SearchProblems { get; } = new(StringComparer.Ordinal);
        // The local tools as dotnet resolves them: package ID, version and the manifest that pins them.
        public List<(string Id, string Version, string Manifest)> Tools { get; } = [];
        public string? GlobalJb { get; set; }
        public string Listing { get; set; } = """{"version": 1, "parameters": "--outdated", "projects": []}""";
        public int ListingExit { get; set; }
        public string SdkIndex { get; set; } = File.ReadAllText(Path.Combine(Recorded, "releases-index.json"));
        public string? RiderApp { get; private set; }
        // The network is off: every answer is the one the real commands gave without it.
        public bool Offline { get; set; }
        public ConcurrentQueue<ProcessRequest> Requests { get; } = [];

        public string Write(string name, string text)
        {
            var path = Path.Combine(Repository, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        public void InstallRider(string version)
            => RiderApp = Path.GetDirectoryName(Path.GetDirectoryName(Write("Applications/Rider.app/Contents/Info.plist",
                $"<plist><dict><key>CFBundleShortVersionString</key><string>{version}</string></dict></plist>")));

        public MachineHost Host => new()
        {
            Run = RunAsync, RiderApps = RiderApp is null ? [] : [RiderApp], CurrentDirectory = Root,
            SdkReleaseIndex = _ => Offline
                ? throw new InspectionException("feed-unavailable", "The .NET release index could not be read: nodename nor servname provided, or not known (builds.dotnet.microsoft.com:443)", DotNetReleases.IndexUrl)
                : Task.FromResult(SdkIndex)
        };

        public IEnumerable<string> Searched => Requests.Where(request => request.Arguments is ["package", "search", ..]).Select(request => request.Arguments[2]);

        private Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests.Enqueue(request);
            Assert.AreEqual("dotnet", request.Executable);
            Assert.AreEqual(Root, request.Directory);
            Assert.AreEqual("en", request.Environment["DOTNET_CLI_UI_LANGUAGE"]);
            var arguments = request.Arguments;
            ProcessResult result = arguments switch
            {
                ["--version"] => new(0, "11.0.101\n", ""),
                ["tool", "list", "--local", ..] => new(0, JsonSerializer.Serialize(new
                {
                    version = 1,
                    data = Tools.Select(tool => new { manifest = Path.Combine(Repository, tool.Manifest), packageId = tool.Id, version = tool.Version, commands = new[] { "x" } })
                }), ""),
                ["tool", "list", "--global", ..] => new(0, JsonSerializer.Serialize(new
                {
                    version = 1,
                    data = GlobalJb is null ? [] : new[] { new { packageId = Jb, version = GlobalJb, commands = new[] { "jb" } } }
                }), ""),
                ["list", _, "package", "--outdated", ..] => Offline
                    ? new(1, OfflineListing, "")
                    : new(ListingExit, Listing, ""),
                ["package", "search", var id, "--exact-match", "--format", "json", ..] => Offline
                    ? new(0, OfflineSearch, "")
                    : new(0, JsonSerializer.Serialize(new
                    {
                        version = 2,
                        problems = SearchProblems.GetValueOrDefault(id.ToLowerInvariant(), []),
                        searchResult = new[] { new { sourceName = "nuget.org", packages = Versions.GetValueOrDefault(id.ToLowerInvariant(), []).Select(version => new { id, version }) } }
                    }), ""),
                _ => throw new AssertFailedException("unexpected command: dotnet " + string.Join(' ', arguments))
            };
            return Task.FromResult(result);
        }
    }

    private static string Manifest(bool isRoot, params (string Id, string Version)[] tools)
        => JsonSerializer.Serialize(new { version = 1, isRoot, tools = tools.ToDictionary(tool => tool.Id, tool => new { version = tool.Version, commands = new[] { "x" } }) });

    private static string Packages(string root, params (string Project, (string Id, string Resolved, string Latest)[] Packages)[] projects)
        => JsonSerializer.Serialize(new
        {
            version = 1,
            parameters = "--outdated",
            projects = projects.Select(project => new
            {
                path = Path.Combine(root, project.Project),
                frameworks = new[] { new { framework = "net11.0", topLevelPackages = project.Packages.Select(package => new { id = package.Id, resolvedVersion = package.Resolved, latestVersion = package.Latest }) } }
            })
        });

    private async Task<(int Exit, string Output, string Error)> RunAsync(Machine machine, params string[] arguments)
    {
        await using var output = new StringWriter();
        await using var error = new StringWriter();
        var exit = await CliApplication.RunAsync(["outdated", .. arguments], output, error, packageSource: null, context.CancellationToken, machine.Host);
        return (exit, output.ToString(), error.ToString());
    }

    [TestMethod]
    public async Task NothingOutdated_PassesWithExitZeroAndNamesTheChecks()
    {
        var machine = new Machine(context);
        var result = await RunAsync(machine);

        Assert.AreEqual(0, result.Exit);
        Assert.AreEqual("", result.Error);
        Assert.StartsWith($"ref outdated  {Path.GetFileName(machine.Root)}/App.slnx\n  checked    packages (dotnet list package --outdated); local tools and global.json msbuild-sdks (dotnet package search); the global.json SDK (.NET release index)\n", result.Output);
        Assert.Contains("  Rider      not found on this machine (looked for Rider.app on macOS), so jb is not compared with it\n", result.Output);
        Assert.EndsWith("\nPASS  nothing is outdated\n", result.Output);
        var listing = machine.Requests.Single(request => request.Arguments[0] == "list");
        Assert.AreEqual((await RunAsync(machine, "--plain")).Output, result.Output);
        CollectionAssert.AreEqual(new[] { "list", Path.Combine(machine.Root, "App.slnx"), "package", "--outdated", "--format", "json" }, listing.Arguments.ToArray());
    }

    [TestMethod]
    public async Task MsbuildSdks_ComeFromTheGlobalJsonTheSdkUses()
    {
        // The first global.json up the folders, comments included; the report names it from the solution's folder.
        var machine = new Machine(context, "src");
        machine.Write("global.json", """
            {
              // the SDK accepts comments
              "sdk": {"version": "11.0.101"},
              "msbuild-sdks": {"MSTest.Sdk": "4.5.2", "Microsoft.Build.NoTargets": "3.7.0"},
            }
            """);
        machine.Versions["mstest.sdk"] = ["4.5.1", "4.5.2", "4.5.3", "4.6.0-preview.1"];
        machine.Versions["microsoft.build.notargets"] = ["3.7.0"];
        var result = await RunAsync(machine);

        Assert.AreEqual(1, result.Exit);
        Assert.Contains("  outdated   MSTest.Sdk  4.5.2 -> 4.5.3 (patch)  ../global.json msbuild-sdks\n", result.Output);
        Assert.DoesNotContain("NoTargets", result.Output);
        Assert.DoesNotContain(".NET SDK", result.Output);
        Assert.EndsWith("\nFAIL  1 outdated version\n", result.Output);
    }

    [TestMethod]
    public async Task AManifestThatDotnetNeverReads_IsNamedAndItsToolsAreStillChecked()
    {
        // Seen in nami on 2026-12-09: the root dotnet-tools.json with RefTrace was never restored.
        var machine = new Machine(context);
        machine.Write(".config/dotnet-tools.json", Manifest(true, (Jb, "2026.3.1")));
        machine.Write("dotnet-tools.json", Manifest(true, ("reftrace", "0.12.1")));
        machine.Tools.Add((Jb, "2026.3.1", ".config/dotnet-tools.json"));
        machine.Versions[Jb] = ["2026.3.1"];
        machine.Versions["reftrace"] = ["0.12.1", "0.15.0"];
        var result = await RunAsync(machine);

        Assert.AreEqual(1, result.Exit);
        Assert.Contains("  not read   dotnet-tools.json: dotnet reads .config/dotnet-tools.json first and stops there (isRoot). Move its tools into that manifest and delete this file.\n", result.Output);
        // Whoever moves the tools over needs their newest versions too.
        Assert.Contains("  outdated   reftrace  0.12.1 -> 0.15.0 (minor)  dotnet-tools.json (not read)\n", result.Output);
        Assert.EndsWith("\nFAIL  1 outdated version, 1 tool manifest that dotnet never reads\n", result.Output);

        // Without isRoot dotnet reads on, and a manifest without tools pins nothing.
        machine.Write(".config/dotnet-tools.json", Manifest(false, (Jb, "2026.3.1")));
        machine.Tools.Add(("reftrace", "0.15.0", "dotnet-tools.json"));
        machine.Write("dotnet-tools.json", Manifest(true, ("reftrace", "0.15.0")));
        Assert.AreEqual(0, (await RunAsync(machine)).Exit);
        machine.Tools.RemoveAt(1);
        machine.Write(".config/dotnet-tools.json", Manifest(true, (Jb, "2026.3.1")));
        machine.Write("dotnet-tools.json", Manifest(true));
        var none = await RunAsync(machine);
        Assert.AreEqual(0, none.Exit);
        Assert.DoesNotContain("not read", none.Output);
    }

    [TestMethod]
    public async Task Pins_NewerToolsAndSdksComeFromThePackageSourcesAndAMissingPackageIsNoAllClear()
    {
        var machine = new Machine(context);
        machine.Write("global.json", """{"msbuild-sdks": {"MSTest.Sdk": "4.5.2"}}""");
        machine.Tools.AddRange([(Jb, "2026.3.0.2", ".config/dotnet-tools.json"), ("reftrace", "0.15.0", ".config/dotnet-tools.json"), ("gone.tool", "1.0.0", ".config/dotnet-tools.json")]);
        machine.Versions["mstest.sdk"] = ["4.5.1", "4.5.2", "4.5.3", "4.6.0-preview.1"];
        machine.Versions[Jb] = ["2026.3.0.2", "2026.3.1"];
        machine.Versions["reftrace"] = ["0.15.0"];
        var result = await RunAsync(machine);

        // The pins in the order of their files, then of their names.
        Assert.Contains(string.Join('\n',
            "  outdated   jetbrains.resharper.globaltools  2026.3.0.2 -> 2026.3.1 (patch)  .config/dotnet-tools.json",
            "  outdated   MSTest.Sdk                       4.5.2 -> 4.5.3 (patch)          global.json msbuild-sdks"), result.Output);
        Assert.Contains("  not checked: gone.tool (.config/dotnet-tools.json) is on no package source\n", result.Output);
        // A check that could not run is exit 2 and never a pass.
        Assert.AreEqual(2, result.Exit);
        Assert.DoesNotContain("PASS", result.Output);
        Assert.EndsWith("\nINCOMPLETE  1 check could not run; found so far: 2 outdated versions\n", result.Output);
        CollectionAssert.AreEquivalent(new[] { "gone.tool", Jb, "mstest.sdk", "reftrace" }, machine.Searched.ToArray());
        Assert.IsFalse(machine.Requests.Any(request => request.Arguments.Contains("--prerelease") || request.Arguments.Contains("--include-prerelease")));
    }

    [TestMethod]
    public async Task APrereleasePin_IsComparedWithPrereleasesTooAndTheOptionDoesItForEveryVersion()
    {
        var machine = new Machine(context);
        machine.Write("global.json", """{"msbuild-sdks": {"MSTest.Sdk": "4.6.0-preview.1", "Other.Sdk": "1.0.0"}}""");
        machine.Versions["mstest.sdk"] = ["4.5.3", "4.6.0-preview.1", "4.6.0-preview.2"];
        machine.Versions["other.sdk"] = ["1.0.0", "2.0.0-rc.1"];
        var result = await RunAsync(machine);

        Assert.Contains("MSTest.Sdk  4.6.0-preview.1 -> 4.6.0-preview.2 (prerelease)", result.Output);
        Assert.DoesNotContain("Other.Sdk", result.Output);
        Assert.IsTrue(machine.Requests.Single(request => request.Arguments is ["package", "search", "mstest.sdk", ..]).Arguments.Contains("--prerelease"));
        Assert.IsFalse(machine.Requests.Single(request => request.Arguments is ["package", "search", "other.sdk", ..]).Arguments.Contains("--prerelease"));

        var all = await RunAsync(machine, "--prerelease");
        Assert.Contains("Other.Sdk   1.0.0 -> 2.0.0-rc.1 (major)", all.Output);
        Assert.Contains("prereleases count for every version", all.Output);
        Assert.Contains("--include-prerelease", machine.Requests.Last(request => request.Arguments[0] == "list").Arguments.ToArray());
    }

    [TestMethod]
    public async Task AFailedPackageCheck_ExitsTwoWithItsErrorQuotedAndKeepsWhatTheOthersFound()
    {
        var machine = new Machine(context) { ListingExit = 1, Listing = "error: restore failed" };
        machine.Tools.Add(("reftrace", "0.12.1", "dotnet-tools.json"));
        machine.Versions["reftrace"] = ["0.12.1", "0.15.0"];
        var failed = await RunAsync(machine);
        Assert.AreEqual(2, failed.Exit);
        Assert.Contains("  outdated   reftrace  0.12.1 -> 0.15.0 (minor)  dotnet-tools.json\n", failed.Output);
        Assert.Contains("  not checked: the package check could not run: error: restore failed\n", failed.Output);
        Assert.DoesNotContain("PASS", failed.Output);

        // dotnet list package on nami d3925eb, with bun behind mise's shim in an untrusted folder (2026-12-09):
        // exit 1 and valid JSON without projects. It read as "nothing outdated" until the problems were read.
        machine.Listing = """
            {"version": 1, "parameters": "--outdated", "projects": [],
             "problems": [{"level": "error", "text": "Restore failed. Run `dotnet restore` for more details on the issue."}]}
            """;
        var restore = await RunAsync(machine);
        Assert.AreEqual(2, restore.Exit);
        Assert.Contains("not checked: the package check could not run: Restore failed. Run `dotnet restore` for more details on the issue.\n", restore.Output);
        Assert.EndsWith("\nINCOMPLETE  1 check could not run; found so far: 1 outdated version\n", restore.Output);

        // Every .esproj gets an error-level "not a PackageReference project"; that is no failure.
        machine.Tools.Clear();
        machine.Listing = """
            {"projects": [], "problems": [{"project": "/repo/src/nami.mcp/nami.mcp.esproj", "level": "error",
              "text": "The project '/repo/src/nami.mcp/nami.mcp.esproj' is not a PackageReference project. This command only supports NuGet PackageReference projects."}]}
            """;
        var esproj = await RunAsync(machine);
        Assert.AreEqual(0, esproj.Exit);
        Assert.EndsWith("\nPASS  nothing is outdated\n", esproj.Output);
    }

    // An .esproj has no packages. An old project has, and dotnet says the same sentence about both.
    [TestMethod]
    public async Task ProjectsWithPackagesConfig_AreNamedAsNotChecked()
    {
        var machine = new Machine(context);
        machine.Write("Kunde/packages.config", "<packages/>");
        machine.Write("Lager/packages.config", "<packages/>");
        machine.Listing = JsonSerializer.Serialize(new
        {
            projects = Array.Empty<object>(),
            problems = new[] { "Kunde/Kunde.csproj", "Lager/Lager.csproj", "Web/Web.esproj" }.Select(name => new
            {
                project = Path.Combine(machine.Root, name), level = "error",
                text = $"The project '{Path.Combine(machine.Root, name)}' is not a PackageReference project. This command only supports NuGet PackageReference projects."
            })
        });

        var result = await RunAsync(machine);

        Assert.AreEqual(2, result.Exit, result.Output);
        Assert.Contains("not checked: ref does not read packages.config, which these projects use: Kunde/Kunde.csproj, Lager/Lager.csproj\n", result.Output);
        Assert.DoesNotContain("Web.esproj", result.Output);
    }

    [TestMethod]
    public async Task OneVersionPinnedInSeveralFiles_IsOneRowThatNamesTheFiles()
    {
        var machine = new Machine(context);
        machine.Write(".config/dotnet-tools.json", Manifest(true, (Jb, "2026.3.0.2")));
        machine.Write("dotnet-tools.json", Manifest(true, (Jb, "2026.3.0.2")));
        machine.Tools.Add((Jb, "2026.3.0.2", ".config/dotnet-tools.json"));
        machine.Versions[Jb] = ["2026.3.0.2", "2026.3.1"];
        var result = await RunAsync(machine);
        Assert.Contains("2026.3.0.2 -> 2026.3.1 (patch)  2 places: .config/dotnet-tools.json, dotnet-tools.json (not read)\n", result.Output);
        Assert.AreEqual(1, result.Output.Split('\n').Count(line => line.StartsWith("  outdated", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task PackagesThatMSTestSdkAdds_FoldIntoOneLineAndPinsComeFirst()
    {
        var machine = new Machine(context);
        machine.Write("global.json", """{"msbuild-sdks": {"MSTest.Sdk": "4.5.2"}}""");
        machine.Versions["mstest.sdk"] = ["4.5.2", "4.5.3"];
        (string, string, string)[] packages = [("MSTest.TestAdapter", "4.5.2", "4.5.3"), ("Microsoft.Testing.Extensions.Retry", "4.5.2", "4.5.3"), ("ModelContextProtocol", "2.3.0", "2.4.1")];
        machine.Listing = Packages(machine.Root, ("tests/Unit/Unit.csproj", packages), ("tests/Integration/Integration.csproj", packages));
        var result = await RunAsync(machine);

        Assert.AreEqual(1, result.Exit);
        // A version outdated in several projects is one row.
        Assert.Contains(string.Join('\n',
            "  outdated   MSTest.Sdk            4.5.2 -> 4.5.3 (patch)  global.json msbuild-sdks",
            "  outdated   ModelContextProtocol  2.3.0 -> 2.4.1 (minor)  2 projects: Integration, Unit"), result.Output);
        Assert.Contains("  2 packages that MSTest.Sdk adds have newer versions (Microsoft.Testing.Extensions.Retry, MSTest.TestAdapter). "
            + "MSTest.Sdk 4.5.2 sets their versions, so raise MSTest.Sdk (global.json msbuild-sdks), not each package.\n", result.Output);
        Assert.DoesNotContain("outdated   MSTest.TestAdapter", result.Output);
        Assert.EndsWith("\nFAIL  2 outdated versions\n", result.Output);

        // When MSTest.Sdk has no newer release, nothing can be raised, so the line is no finding.
        machine.Write("global.json", """{"msbuild-sdks": {"MSTest.Sdk": "4.5.3"}}""");
        machine.Listing = Packages(machine.Root, ("tests/Unit/Unit.csproj", [("MSTest.TestAdapter", "4.5.3", "4.5.4")]));
        var current = await RunAsync(machine);
        Assert.AreEqual(0, current.Exit);
        Assert.Contains("  1 package that MSTest.Sdk adds has a newer version (MSTest.TestAdapter). MSTest.Sdk 4.5.3 (global.json msbuild-sdks) sets their versions and has no newer release, so there is nothing to raise.\n", current.Output);
    }

    [TestMethod]
    public async Task PackagesThatMSTestSdkAdds_DoesNotClaimNoNewerReleaseWhenLookupFails()
    {
        var machine = new Machine(context);
        machine.Write("global.json", """{"msbuild-sdks": {"MSTest.Sdk": "4.5.2"}}""");
        machine.SearchProblems["mstest.sdk"] = ["Unable to load the service index for source https://api.nuget.org/v3/index.json."];
        machine.Listing = Packages(machine.Root, ("tests/Unit/Unit.csproj", [("MSTest.TestAdapter", "4.5.2", "4.5.3")]));

        var result = await RunAsync(machine);

        Assert.AreEqual(2, result.Exit, result.Output);
        Assert.DoesNotContain("has no newer release", result.Output);
        Assert.Contains("could not be checked", result.Output);
    }

    // What `dotnet list package`, `dotnet tool list` and `dotnet package search` printed on 2026-12-10 (SDK 11.0.101)
    // for the solution that Recorded/outdated/README.md describes, and Microsoft's release index of that day.
    [TestMethod]
    public async Task Recorded_OutputOfTheRealCommandsGivesTheRowsOfTheSolution()
    {
        var machine = new Machine(context);
        machine.Listing = (await File.ReadAllTextAsync(Path.Combine(Recorded, "list-package.json"), context.CancellationToken))
            .Replace("/repo", machine.Root.Replace("\\", "\\\\"));
        machine.Write("global.json", """{"sdk": {"version": "11.0.100", "rollForward": "latestFeature"}, "msbuild-sdks": {"MSTest.Sdk": "4.5.2"}}""");
        using var tools = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Recorded, "tool-list.json"), context.CancellationToken));
        foreach (var tool in tools.RootElement.GetProperty("data").EnumerateArray())
            machine.Tools.Add((tool.GetProperty("packageId").GetString()!, tool.GetProperty("version").GetString()!, Path.GetFileName(tool.GetProperty("manifest").GetString()!)));
        foreach (var id in new[] { "mstest.sdk", Jb, "reftrace" })
        {
            using var search = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Recorded, $"search-{id}.json"), context.CancellationToken));
            machine.Versions[id] = [.. search.RootElement.GetProperty("searchResult")[0].GetProperty("packages").EnumerateArray().Select(package => package.GetProperty("version").GetString()!)];
        }
        var result = await RunAsync(machine);

        Assert.AreEqual(1, result.Exit);
        Assert.Contains(string.Join('\n',
            "  outdated   jetbrains.resharper.globaltools  2026.3.0.2 -> 2026.3.1 (patch)  dotnet-tools.json",
            "  outdated   reftrace                         0.15.0 -> 0.16.0 (minor)        dotnet-tools.json",
            "  outdated   MSTest.Sdk                       4.5.2 -> 4.5.3 (patch)          global.json msbuild-sdks",
            "  outdated   .NET SDK                         11.0.100 -> 11.0.101 (patch)    global.json sdk",
            "  outdated   Humanizer.Core                   2.8.26 -> 3.0.10 (major)        App/App.csproj",
            "  outdated   Newtonsoft.Json                  13.0.1 -> 13.0.4 (patch)        App/App.csproj"), result.Output);
        Assert.EndsWith("\nFAIL  6 outdated versions\n", result.Output);
    }

    [TestMethod]
    public async Task WithoutTheNetwork_ItSaysPlainlyThatItNeedsIt()
    {
        var machine = new Machine(context) { Offline = true };
        machine.Write("global.json", """{"sdk": {"version": "11.0.100"}, "msbuild-sdks": {"MSTest.Sdk": "4.5.2"}}""");
        machine.Tools.Add((Jb, "2026.3.1", "dotnet-tools.json"));
        var result = await RunAsync(machine);

        Assert.AreEqual(2, result.Exit);
        Assert.AreEqual("", result.Error);
        Assert.DoesNotContain("PASS", result.Output);
        Assert.DoesNotContain("  outdated   ", result.Output);
        Assert.Contains("  not checked: jetbrains.resharper.globaltools, MSTest.Sdk could not be looked up: Unable to load the service index for source https://api.nuget.org/v3/index.json.\n", result.Output);
        Assert.Contains("  not checked: the .NET SDK check could not run: The .NET release index could not be read: nodename nor servname provided, or not known", result.Output);
        Assert.Contains("  not checked: the package check could not run: error: Unable to load the service index for source https://api.nuget.org/v3/index.json. "
            + "/ error: nodename nor servname provided, or not known (api.nuget.org:443) / ", result.Output);
        Assert.EndsWith("\n  A package source or the .NET release index did not answer. `ref outdated` asks them for newer versions, so it needs the network: run it again when the network is back.\n"
            + "\nINCOMPLETE  3 checks could not run\n", result.Output);
    }

    [TestMethod]
    public async Task Sdk_TheNewestOfItsChannelAndOfALaterChannelAreNamed()
    {
        var machine = new Machine(context);
        machine.Write("global.json", """{"sdk": {"version": "10.0.100"}}""");
        var older = await RunAsync(machine);
        Assert.AreEqual(1, older.Exit);
        Assert.Contains(string.Join('\n',
            "  outdated   .NET SDK  10.0.100 -> 10.0.405 (feature band)  global.json sdk",
            "  outdated   .NET SDK  10.0.100 -> 11.0.101 (major)         global.json sdk"), older.Output);

        machine.Write("global.json", """{"sdk": {"version": "11.0.101"}}""");
        Assert.AreEqual(0, (await RunAsync(machine)).Exit);

        // A preview channel counts for a preview pin and with --prerelease, not for a stable pin.
        machine.SdkIndex = """{"releases-index": [{"channel-version": "12.0", "latest-sdk": "12.0.100-preview.2.27101.3"}, {"channel-version": "11.0", "latest-sdk": "11.0.101"}]}""";
        Assert.AreEqual(0, (await RunAsync(machine)).Exit);
        Assert.Contains(".NET SDK  11.0.101 -> 12.0.100-preview.2.27101.3 (major)", (await RunAsync(machine, "--prerelease")).Output);
        machine.Write("global.json", """{"sdk": {"version": "12.0.100-preview.1.27001.1"}}""");
        Assert.Contains(".NET SDK  12.0.100-preview.1.27001.1 -> 12.0.100-preview.2.27101.3 (prerelease)", (await RunAsync(machine)).Output);

        machine.SdkIndex = "{}";
        var unreadable = await RunAsync(machine);
        Assert.AreEqual(2, unreadable.Exit);
        Assert.Contains("not checked: the .NET SDK check could not run: The .NET release index has no releases-index list.", unreadable.Output);
    }

    [TestMethod]
    public async Task Rider_EachJbIsComparedWithItAndAnOlderOneGetsItsExactUpdate()
    {
        var machine = new Machine(context) { GlobalJb = "2026.3.1" };
        machine.InstallRider("2026.3.1");
        machine.Write("dotnet-tools.json", Manifest(true, (Jb, "2026.3.0.2")));
        machine.Tools.Add((Jb, "2026.3.0.2", "dotnet-tools.json"));
        machine.Versions[Jb] = ["2026.3.0.2", "2026.3.1"];
        var result = await RunAsync(machine);

        Assert.AreEqual(1, result.Exit);
        Assert.Contains(string.Join('\n',
            $"  Rider      2026.3.1 ({machine.RiderApp})",
            "    jb 2026.3.0.2, pinned in dotnet-tools.json, is older than Rider: dotnet tool update JetBrains.ReSharper.GlobalTools --version 2026.3.1 --tool-manifest dotnet-tools.json",
            "    jb 2026.3.1, installed globally, is Rider's version"), result.Output);
        Assert.EndsWith("\nFAIL  1 outdated version, 1 jb older than Rider\n", result.Output);

        // The update as arguments, for a job that applies it in the solution's folder.
        var json = await RunAsync(machine, "--json");
        using var document = JsonDocument.Parse(json.Output);
        Assert.AreEqual("outdated", document.RootElement.GetProperty("kind").GetString());
        var data = document.RootElement.GetProperty("data");
        Assert.AreEqual(("fail", machine.Root), (data.GetProperty("verdict").GetString(), data.GetProperty("root").GetString()));
        var rider = data.GetProperty("rider");
        Assert.AreEqual(("2026.3.1", machine.RiderApp), (rider.GetProperty("version").GetString(), rider.GetProperty("app").GetString()));
        var pinned = rider.GetProperty("jb")[0];
        Assert.AreEqual(("tool-manifest", "2026.3.0.2", "dotnet-tools.json", "older"),
            (pinned.GetProperty("scope").GetString(), pinned.GetProperty("version").GetString(), pinned.GetProperty("manifest").GetString(), pinned.GetProperty("relation").GetString()));
        CollectionAssert.AreEqual(new[] { "dotnet", "tool", "update", "JetBrains.ReSharper.GlobalTools", "--version", "2026.3.1", "--tool-manifest", "dotnet-tools.json" },
            pinned.GetProperty("update").EnumerateArray().Select(argument => argument.GetString()).ToArray());
        Assert.IsFalse(rider.GetProperty("jb")[1].TryGetProperty("update", out _));
        var row = data.GetProperty("outdated")[0];
        Assert.AreEqual(("tool", Jb, "2026.3.0.2", "2026.3.1", "patch", "dotnet-tools.json"),
            (row.GetProperty("kind").GetString(), row.GetProperty("id").GetString(), row.GetProperty("current").GetString(), row.GetProperty("latest").GetString(),
                row.GetProperty("step").GetString(), row.GetProperty("places")[0].GetString()));

        // A global jb behind Rider fails on its own, with the global update.
        machine.GlobalJb = "2026.3.0.2";
        machine.Tools[0] = (Jb, "2026.3.1", "dotnet-tools.json");
        var global = await RunAsync(machine);
        Assert.AreEqual(1, global.Exit);
        Assert.Contains("    jb 2026.3.0.2, installed globally, is older than Rider: dotnet tool update --global JetBrains.ReSharper.GlobalTools --version 2026.3.1\n", global.Output);
        Assert.EndsWith("\nFAIL  1 jb older than Rider\n", global.Output);
    }

    [TestMethod]
    public async Task Rider_ANewerJbOrAVersionNoSourceListsIsSaidAndDoesNotFail()
    {
        // Rider is updated in JetBrains Toolbox, which this command can only say.
        var machine = new Machine(context) { GlobalJb = "2026.3.1" };
        machine.InstallRider("2026.3.0.2");
        machine.Versions[Jb] = ["2026.3.0.2", "2026.3.1"];
        var newer = await RunAsync(machine);
        Assert.AreEqual(0, newer.Exit);
        Assert.Contains("    jb 2026.3.1, installed globally, is newer than Rider: update Rider in JetBrains Toolbox\n", newer.Output);

        machine.InstallRider("2026.3.2");
        var ahead = await RunAsync(machine);
        Assert.AreEqual(0, ahead.Exit);
        Assert.Contains("    jb 2026.3.1, installed globally, is older than Rider\n", ahead.Output);
        Assert.Contains("  No package source lists JetBrains.ReSharper.GlobalTools 2026.3.2 yet, so there is no jb to raise to Rider's version.\n", ahead.Output);

        machine.GlobalJb = null;
        Assert.Contains("  Rider      2026.3.2 (" + machine.RiderApp + "); no jb is pinned here or installed globally\n", (await RunAsync(machine)).Output);
    }

    [TestMethod]
    public async Task InputsThatCannotBeRead_AreErrors()
    {
        var machine = new Machine(context);
        var missing = await RunAsync(machine, "missing");
        Assert.AreEqual(2, missing.Exit);
        Assert.Contains("error [path-not-found]", missing.Error);

        machine.Write("global.json", "{ not json");
        var broken = await RunAsync(machine);
        Assert.AreEqual(2, broken.Exit);
        Assert.Contains("not checked: global.json or a tool manifest could not be read:", broken.Output);
    }

    [TestMethod]
    public async Task Help_DescribesTheCommand()
    {
        var help = await Fixtures.RunCliAsync(context, "outdated", "--help");
        Assert.AreEqual(0, help.Exit);
        foreach (var option in new[] { "--prerelease", "--json" }) Assert.Contains(option, help.Output);
        Assert.Contains("outdated [<solution>]", (await Fixtures.RunCliAsync(context, "help")).Output);
    }

    [TestMethod]
    public async Task PartialSourceFailureAndSdkBuildMetadata_ReportIncompleteAndPatchStep()
    {
        var machine = new Machine(context) { GlobalJb = "2026.3.1" };
        machine.InstallRider("2026.3.2");
        machine.Write("global.json", """{"sdk": {"version": "11.0.100+build1"}, "msbuild-sdks": {"MSTest.Sdk": "4.5.2"}}""");
        machine.SdkIndex = """{"releases-index": [{"channel-version": "11.0", "latest-sdk": "11.0.101"}]}""";
        machine.Versions["mstest.sdk"] = ["4.5.2"];
        machine.SearchProblems["mstest.sdk"] = ["private-feed returned HTTP 401"];
        machine.Versions[Jb] = ["2026.3.1"];
        machine.SearchProblems[Jb] = ["private-feed returned HTTP 401"];

        var result = await RunAsync(machine);
        Assert.AreEqual(2, result.Exit, result.Output);
        Assert.Contains("MSTest.Sdk could not be looked up: private-feed returned HTTP 401", result.Output);
        Assert.Contains("JetBrains.ReSharper.GlobalTools could not be looked up for the comparison with Rider: private-feed returned HTTP 401", result.Output);
        Assert.DoesNotContain("No package source lists JetBrains.ReSharper.GlobalTools 2026.3.2 yet", result.Output);
        Assert.Contains(".NET SDK  11.0.100+build1 -> 11.0.101 (patch)", result.Output);
    }

    [TestMethod]
    public async Task Sdk_TwoPartVersion_ComputesStepWithoutThrowing()
    {
        var machine = new Machine(context);
        machine.Write("global.json", """{"sdk": {"version": "11.0"}}""");
        machine.SdkIndex = """{"releases-index": [{"channel-version": "11.0", "latest-sdk": "11.0.101"}]}""";
        var result = await RunAsync(machine);
        Assert.AreEqual(1, result.Exit, result.Output + result.Error);
        Assert.Contains(".NET SDK  11.0 -> 11.0.101 (feature band)", result.Output);
    }

    [TestMethod]
    public async Task PrereleaseOnlyPackage_NotFoundAtSources_IsCheckedOnceAgainstPrereleasesAndPassesWhenCurrent()
    {
        var machine = new Machine(context);
        machine.Listing = Packages(machine.Root,
            ("src/A/A.csproj", [("JonSkeet.RoslynAnalyzers", "1.0.0-beta.7", "Not found at the sources")]),
            ("src/B/B.csproj", [("JonSkeet.RoslynAnalyzers", "1.0.0-beta.7", "Not found at the sources")]));
        machine.Versions["jonskeet.roslynanalyzers"] = ["1.0.0-beta.6", "1.0.0-beta.7"];

        var result = await RunAsync(machine);

        Assert.AreEqual(0, result.Exit, result.Output + result.Error);
        Assert.DoesNotContain("not checked:", result.Output);
        Assert.EndsWith("\nPASS  nothing is outdated\n", result.Output);
        var search = Assert.ContainsSingle(machine.Requests.Where(request => request.Arguments is ["package", "search", "jonskeet.roslynanalyzers", ..]));
        Assert.IsTrue(search.Arguments.Contains("--prerelease"));
    }

    [TestMethod]
    public async Task PrereleaseOnlyPackage_NotFoundAtSources_ReportsNewerPrereleaseOnceAcrossProjects()
    {
        var machine = new Machine(context);
        machine.Listing = Packages(machine.Root,
            ("src/A/A.csproj", [("JonSkeet.RoslynAnalyzers", "1.0.0-beta.7", "Not found at the sources")]),
            ("src/B/B.csproj", [("JonSkeet.RoslynAnalyzers", "1.0.0-beta.7", "Not found at the sources")]));
        machine.Versions["jonskeet.roslynanalyzers"] = ["1.0.0-beta.7", "1.0.0-beta.8"];

        var result = await RunAsync(machine);

        Assert.AreEqual(1, result.Exit, result.Output + result.Error);
        Assert.DoesNotContain("not checked:", result.Output);
        Assert.Contains("  outdated   JonSkeet.RoslynAnalyzers  1.0.0-beta.7 -> 1.0.0-beta.8 (prerelease)  2 projects: A, B\n", result.Output);
        Assert.EndsWith("\nFAIL  1 outdated version\n", result.Output);
        Assert.AreEqual(1, machine.Searched.Count(id => id == "jonskeet.roslynanalyzers"));
    }

    [TestMethod]
    public async Task UnresolvablePackageAcrossProjects_GroupsIntoOneNotCheckedLine()
    {
        var machine = new Machine(context);
        machine.Listing = Packages(machine.Root,
            ("src/A/A.csproj", [("Private.Lib", "1.0.0", "Not found at the sources")]),
            ("src/B/B.csproj", [("Private.Lib", "1.0.0", "Not found at the sources")]));

        var result = await RunAsync(machine);

        Assert.AreEqual(2, result.Exit, result.Output + result.Error);
        Assert.Contains("  not checked: Private.Lib 1.0.0 (2 projects: A, B) was not compared: the package sources answered \"Not found at the sources\"\n", result.Output);
        Assert.AreEqual(1, result.Output.Split('\n').Count(line => line.StartsWith("  not checked:", StringComparison.Ordinal)));
        Assert.EndsWith("\nINCOMPLETE  1 check could not run\n", result.Output);
    }
}
