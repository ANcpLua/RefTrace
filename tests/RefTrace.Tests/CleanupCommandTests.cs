using System.Collections.Concurrent;
using System.Text.Json;
using RefTrace.Build;
using RefTrace.Cli;

namespace RefTrace.Tests;

// `ref cleanup` with jb replaced and a real Git working tree. It keeps the behaviour of the standalone `why`
// command (docs/prd/agent-diagnostics.md, "Parity: cleanup"): it touches the named files only, because other
// agents may edit the same checkout.
[TestClass]
public sealed class CleanupCommandTests(TestContext context)
{
    private sealed class Checkout
    {
        private Checkout(string root)
        {
            Root = root;
            Mine = Path.Combine(root, "src", "Mine.cs");
            Theirs = Path.Combine(root, "src", "Theirs.cs");
        }

        public string Root { get; }
        public string Mine { get; }
        public string Theirs { get; }
        public string? Manifest { get; set; } = "dotnet-tools.json";
        // What jb does to the working tree while it runs.
        public Action Jb { get; set; } = () => { };
        public int JbExit { get; set; }
        public string JbOutput { get; set; } = "JetBrains Cleanup Code 2026.3.1\nRunning on ARM64 OS in ARM64 architecture\n";
        public bool InGit { get; set; } = true;
        public ConcurrentQueue<ProcessRequest> Requests { get; } = [];
        public ProcessRequest Cleanup => Requests.Single(request => request.Arguments.Contains("cleanupcode"));

        public static async Task<Checkout> CreateAsync(TestContext context)
        {
            var checkout = new Checkout(PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "cleanup-" + Guid.NewGuid().ToString("N"))).FullName));
            await File.WriteAllTextAsync(Path.Combine(checkout.Root, "App.slnx"), "<Solution />\n", context.CancellationToken);
            Directory.CreateDirectory(Path.Combine(checkout.Root, "src"));
            await File.WriteAllTextAsync(checkout.Mine, "class  X{ }\n", context.CancellationToken);
            await File.WriteAllTextAsync(checkout.Theirs, "class  X{ }\n", context.CancellationToken);
            foreach (string[] arguments in new[] { new[] { "init", "-q" }, ["add", "-A"], ["-c", "user.email=t@example.test", "-c", "user.name=t", "commit", "-q", "-m", "base"] })
            {
                var git = await ProcessCapture.RunAsync("git", arguments, checkout.Root, TimeSpan.FromMinutes(1), context.CancellationToken, timeProvider: checkout.Host.Time);
                Assert.AreEqual(0, git.ExitCode, git.Error);
            }
            // Another agent's uncommitted edit.
            await File.WriteAllTextAsync(checkout.Theirs, "class  X{ int other_agent; }\n", context.CancellationToken);
            return checkout;
        }

        public MachineHost Host => new() { Run = RunAsync, CacheDirectory = Path.Combine(Root, ".cache"), RiderApps = [], CurrentDirectory = Root };

        private async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken token)
        {
            Requests.Enqueue(request);
            var arguments = request.Arguments;
            if (request.Executable == "git")
                return InGit
                    ? await ProcessCapture.RunAsync(request.Executable, arguments, request.Directory, request.Timeout, token, request.Environment, timeProvider: Host.Time)
                    : new(128, "", "fatal: not a git repository (or any of the parent directories): .git");
            if (request.Executable == "dotnet" && arguments is ["--version"]) return new(0, "11.0.101\n", "");
            if (request.Executable == "dotnet" && arguments is ["tool", "list", ..])
                return new(0, JsonSerializer.Serialize(new
                {
                    version = 1,
                    data = Manifest is null ? [] : new[] { new { packageId = "jetbrains.resharper.globaltools", version = "2026.3.1", commands = new[] { "jb" }, manifest = Path.Combine(Root, Manifest) } }
                }), "");
            Assert.IsTrue(arguments.Contains("cleanupcode"), string.Join(' ', arguments));
            Jb();
            return new(JbExit, JbOutput, "");
        }
    }

    private async Task<(int Exit, string Output, string Error)> RunAsync(Checkout checkout, params string[] arguments)
    {
        await using var output = new StringWriter();
        await using var error = new StringWriter();
        var exit = await CliApplication.RunAsync(["cleanup", .. arguments], output, error, packageSource: null, context.CancellationToken, checkout.Host);
        return (exit, output.ToString(), error.ToString());
    }

    [TestMethod]
    public async Task OnlyTheNamedFiles_AreHandedToJbRelativeToTheSolution()
    {
        var checkout = await Checkout.CreateAsync(context);
        checkout.Jb = () => File.WriteAllText(checkout.Mine, "class X { }\n");
        var result = await RunAsync(checkout, checkout.Mine, "-c", "Release");

        Assert.AreEqual(0, result.Exit);
        Assert.AreEqual("", result.Error);
        var cleanup = checkout.Cleanup;
        // The jb of the tool manifest, with the repository's settings and none of the machine's.
        Assert.AreEqual("dotnet", cleanup.Executable);
        CollectionAssert.AreEqual(new[] { "tool", "run", "jb", "--", "cleanupcode", Path.Combine(checkout.Root, "App.slnx") }, cleanup.Arguments.Take(6).ToArray());
        CollectionAssert.IsSubsetOf(new[]
        {
            "--include=src/Mine.cs", "--profile=Built-in: Reformat & Apply Syntax Style", "--no-updates", "--dotnetcoresdk=11.0.101",
            "--disable-settings-layers=GlobalAll;GlobalPerProduct;SolutionPersonal;ProjectPersonal", "--properties=Configuration=Release",
            "--caches-home=" + Path.Combine(checkout.Root, ".cache", "cleanupcode", "2026.3.1")
        }, cleanup.Arguments.ToArray());
        // jb builds first, so that it resolves the names its style rules depend on.
        Assert.IsFalse(cleanup.Arguments.Contains("--no-build"));
        Assert.AreEqual(string.Join('\n',
            $"ref cleanup  {Path.GetFileName(checkout.Root)}/App.slnx",
            "  jb cleanupcode     JetBrains Cleanup Code 2026.3.1, jb 2026.3.1 pinned in dotnet-tools.json  ·  profile Built-in: Reformat & Apply Syntax Style",
            "  changed    src/Mine.cs",
            "  review the edits with: git diff -- src/Mine.cs",
            "  then build and run the tests: a cleanup changes style, and the build decides whether it still compiles",
            "",
            "PASS  1 file changed, 0 unchanged; no other file changed while jb ran",
            ""), result.Output);
    }

    [TestMethod]
    public async Task OtherFilesThatChangedDuringTheRun_AreNamedAndFail()
    {
        var checkout = await Checkout.CreateAsync(context);
        checkout.Jb = () =>
        {
            File.WriteAllText(checkout.Mine, "class X { }\n");
            File.WriteAllText(checkout.Theirs, "class X { int other_agent; }\n");
            File.WriteAllText(Path.Combine(checkout.Root, "src", "New.cs"), "class Y { }\n");
        };
        var result = await RunAsync(checkout, "src/Mine.cs");

        Assert.AreEqual(1, result.Exit);
        Assert.Contains(string.Join('\n',
            "  these other files changed while jb ran (another agent's edits, or jb went beyond the named files); check them:",
            "    src/New.cs",
            "    src/Theirs.cs",
            "",
            "FAIL  2 other files changed while jb ran; 1 file changed, 0 unchanged"), result.Output);
    }

    [TestMethod]
    public async Task BuildOutput_IsNotAnEdit()
    {
        // jb builds first, and this repository has no .gitignore for its output.
        var checkout = await Checkout.CreateAsync(context);
        checkout.Jb = () =>
        {
            File.WriteAllText(checkout.Mine, "class X { }\n");
            foreach (var name in new[] { "bin/Debug/net11.0/App.dll", "src/obj/project.assets.json" })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(checkout.Root, name))!);
                File.WriteAllText(Path.Combine(checkout.Root, name), "built");
            }
        };
        var result = await RunAsync(checkout, "src/Mine.cs");
        Assert.AreEqual(0, result.Exit);
        Assert.DoesNotContain("other files changed", result.Output);
    }

    [TestMethod]
    public async Task AnUnchangedFile_SaysSo()
    {
        var checkout = await Checkout.CreateAsync(context);
        // The other agent's edit was there before jb ran and stays as it was: it is not named.
        var result = await RunAsync(checkout, "src/Mine.cs", "src/Theirs.cs", "--profile", "Built-in: Full Cleanup");
        Assert.AreEqual(0, result.Exit);
        Assert.Contains("  unchanged  src/Mine.cs\n  unchanged  src/Theirs.cs\n", result.Output);
        Assert.DoesNotContain("git diff", result.Output);
        Assert.Contains("--profile=Built-in: Full Cleanup", checkout.Cleanup.Arguments.ToArray());
        Assert.Contains("--include=src/Mine.cs;src/Theirs.cs", checkout.Cleanup.Arguments.ToArray());
        Assert.EndsWith("\nPASS  0 files changed, 2 unchanged; no other file changed while jb ran\n", result.Output);
    }

    [TestMethod]
    public async Task WhatItCannotScope_IsRefused()
    {
        var checkout = await Checkout.CreateAsync(context);
        var outside = Path.Combine(Path.GetDirectoryName(checkout.Root)!, "outside-" + Guid.NewGuid().ToString("N") + ".cs");
        await File.WriteAllTextAsync(outside, "", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(checkout.Root, "sub.csproj"), "<Project />", context.CancellationToken);
        foreach (var (arguments, code) in new (string[], string)[]
                 {
                     ([Path.Combine(checkout.Root, "App.slnx")], "invalid-argument"),
                     ([Path.Combine(checkout.Root, "missing.cs")], "file-not-found"),
                     ([outside], "invalid-argument"),
                     // A project in place of the solution: jb cleanupcode reads source files through a solution.
                     ([checkout.Mine, "--solution", Path.Combine(checkout.Root, "sub.csproj")], "invalid-argument")
                 })
        {
            var result = await RunAsync(checkout, arguments);
            Assert.AreEqual(2, result.Exit, string.Join(' ', arguments));
            Assert.AreEqual("", result.Output);
            Assert.Contains($"error [{code}]", result.Error);
        }
        Assert.IsEmpty(checkout.Requests);
        Assert.AreEqual(2, (await RunAsync(checkout)).Exit);
    }

    [TestMethod]
    public async Task AJbThatFails_GivesNoResult()
    {
        var checkout = await Checkout.CreateAsync(context);
        checkout.JbExit = 3;
        checkout.JbOutput = "JetBrains Cleanup Code 2026.3.1\nUnhandled exception in the tool";
        var result = await RunAsync(checkout, "src/Mine.cs");
        Assert.AreEqual(2, result.Exit);
        Assert.AreEqual("", result.Output);
        Assert.Contains("error [cleanup-failed]", result.Error);
        Assert.Contains("Unhandled exception in the tool", result.Error);
    }

    [TestMethod]
    public async Task WithoutAPinOrOutsideGit_TheReportSaysWhatThatMeans()
    {
        var checkout = await Checkout.CreateAsync(context);
        checkout.Manifest = null;
        checkout.InGit = false;
        checkout.Jb = () => File.WriteAllText(checkout.Theirs, "changed, and nobody can tell\n");
        var result = await RunAsync(checkout, "src/Mine.cs", "--json");

        Assert.AreEqual(0, result.Exit);
        Assert.AreEqual("jb", checkout.Cleanup.Executable);
        Assert.AreEqual("cleanupcode", checkout.Cleanup.Arguments[0]);
        using var json = JsonDocument.Parse(result.Output);
        Assert.AreEqual("cleanup", json.RootElement.GetProperty("kind").GetString());
        var data = json.RootElement.GetProperty("data");
        Assert.AreEqual(("pass", "global", "JetBrains Cleanup Code 2026.3.1", CleanupInspector.DefaultProfile, false),
            (data.GetProperty("verdict").GetString(), data.GetProperty("origin").GetString(), data.GetProperty("tool").GetString(),
                data.GetProperty("profile").GetString(), data.GetProperty("watchedOtherFiles").GetBoolean()));
        Assert.AreEqual(("src/Mine.cs", false), (data.GetProperty("files")[0].GetProperty("path").GetString(), data.GetProperty("files")[0].GetProperty("changed").GetBoolean()));
        var notes = string.Join('\n', data.GetProperty("notes").EnumerateArray().Select(note => note.GetString()));
        Assert.Contains("this run used the global jb", notes);
        Assert.Contains("in no Git working tree, so files other than the named ones were not watched", notes);
        // The verdict line does not claim what was not checked.
        Assert.EndsWith("\nPASS  0 files changed, 1 unchanged\n", (await RunAsync(checkout, "src/Mine.cs")).Output);
    }

    [TestMethod]
    public async Task Help_DescribesTheCommand()
    {
        var help = await Fixtures.RunCliAsync(context, "cleanup", "--help");
        Assert.AreEqual(0, help.Exit);
        foreach (var option in new[] { "--solution", "--profile", "--configuration", "--json" }) Assert.Contains(option, help.Output);
        Assert.Contains("cleanup <file>...", (await Fixtures.RunCliAsync(context, "help")).Output);
    }

    [TestMethod]
    public async Task RelativeFileResolvesAgainstSolutionRoot_WhenCurrentDirectoryIsOutside()
    {
        var checkout = await Checkout.CreateAsync(context);
        var outsideCwd = PathSpelling.RealPath(Directory.CreateDirectory(
            Path.Combine(context.TestTempDirectory!, "outside-cwd-" + Guid.NewGuid().ToString("N"))).FullName);
        await using var output = new StringWriter();
        await using var error = new StringWriter();

        var exit = await CliApplication.RunAsync(["cleanup", "src/Mine.cs", "-s", checkout.Root],
            output, error, packageSource: null, context.CancellationToken, checkout.Host with { CurrentDirectory = outsideCwd });

        Assert.AreEqual(0, exit, error.ToString() + output);
        Assert.Contains("--include=src/Mine.cs", checkout.Cleanup.Arguments.ToArray());
    }

    [TestMethod]
    public async Task DirectoryAsFile_FailsWithInvalidArgumentNamingDirectory()
    {
        var checkout = await Checkout.CreateAsync(context);
        var relative = await RunAsync(checkout, "src");
        var absolute = await RunAsync(checkout, Path.Combine(checkout.Root, "src"));

        Assert.AreEqual(2, relative.Exit);
        Assert.Contains("error [invalid-argument]", relative.Error);
        Assert.Contains("is a directory, not a file", relative.Error);
        Assert.AreEqual(2, absolute.Exit);
        Assert.Contains("error [invalid-argument]", absolute.Error);
        Assert.Contains("is a directory, not a file", absolute.Error);
        Assert.IsEmpty(checkout.Requests);
    }
}
