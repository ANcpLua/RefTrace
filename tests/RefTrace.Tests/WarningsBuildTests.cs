using System.Collections.Concurrent;
using System.Text.Json;
using RefTrace.Build;
using RefTrace.Cli;

namespace RefTrace.Tests;

// `ref warnings` with the real dotnet and only jb replaced: what the SDK that builds this repository does with
// the properties and the logger the command passes. WarningsCommandTests replaces both engines.
[TestClass]
public sealed class WarningsBuildTests(TestContext context)
{
    // App references Lib, and each has a compiler warning (CS0168) and an analyzer warning that is on by
    // default (CA2200).
    private sealed class Solution
    {
        public Solution(TestContext context, string properties, string rules = "", string targets = "")
        {
            Root = PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "build-" + Guid.NewGuid().ToString("N"))).FullName);
            // Its own files, so that nothing of the repository these tests run in reaches the build.
            Write("Directory.Build.props", $"<Project><PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings>{properties}</PropertyGroup></Project>");
            Write("Directory.Build.targets", $"<Project>{targets}</Project>");
            Write("Directory.Packages.props", "<Project />");
            Write(".editorconfig", "root = true\n" + rules);
            Write("App.slnx", """<Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>""");
            Write("Lib/Lib.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
            Write("Lib/Lib.cs", Source("Lib", "1"));
            Write("App/App.csproj", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup></Project>""");
            Write("App/App.cs", Source("App", "new Lib.Worker().Run()"));
        }

        public string Root { get; }
        // A comma and a semicolon, which MSBuild takes for separators in the switches that name this folder.
        private string Cache => Path.Combine(Root, ".cache, of;tests");
        // Every process the command started, what jb was asked to do, and the variables a process started for it has.
        public ConcurrentQueue<ProcessRequest> Requests { get; } = [];
        public ConcurrentQueue<ProcessRequest> Inspections { get; } = [];
        public string? JbEnvironment { get; private set; }

        public void Write(string name, string text)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        private static string Source(string name, string value) => $$"""
            namespace {{name}};

            public class Worker
            {
                public int Run()
                {
                    int unused;
                    try { return {{value}}; }
                    catch (Exception error) { throw error; }
                }
            }

            """;

        public MachineHost Host => new() { Run = RunAsync, CacheDirectory = Cache, RiderApps = [], CurrentDirectory = Root };

        public static async Task<ProcessResult> DotnetAsync(ProcessRequest request, CancellationToken token)
        {
            // Without worker processes that stay behind and keep a folder of the test open.
            Dictionary<string, string?> environment = new(request.Environment, StringComparer.Ordinal) { ["MSBUILDDISABLENODEREUSE"] = "1" };
            return await ProcessCapture.RunAsync(request.Executable, request.Arguments, request.Directory, request.Timeout, token, environment);
        }

        private async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken token)
        {
            Requests.Enqueue(request);
            var arguments = request.Arguments;
            if (arguments is ["tool", "list", ..])
                return new(0, JsonSerializer.Serialize(new
                {
                    version = 1,
                    data = new[] { new { packageId = "jetbrains.resharper.globaltools", version = "2026.3.2", commands = new[] { "jb" }, manifest = Path.Combine(Root, "dotnet-tools.json") } }
                }), "");
            if (!arguments.Contains("inspectcode")) return await DotnetAsync(request, token);
            Inspections.Enqueue(request);
            JbEnvironment = (await ProcessCapture.RunAsync(OperatingSystem.IsWindows() ? "cmd.exe" : "env", OperatingSystem.IsWindows() ? ["/c", "set"] : [],
                Root, TimeSpan.FromSeconds(30), token, request.Environment, timeProvider: Host.Time)).Output;
            var output = arguments.Single(argument => argument.StartsWith("--output=", StringComparison.Ordinal))["--output=".Length..];
            await File.WriteAllTextAsync(output, WarningsParityTests.Sarif(), token);
            return new(0, "", "");
        }

        // The compiled assemblies in the solution's own bin and obj.
        public string[] Outputs() => Directory.EnumerateFiles(Root, "*.dll", SearchOption.AllDirectories)
            .Where(path => !path.StartsWith(Cache, StringComparison.Ordinal)).ToArray();
    }

    private async Task<(int Exit, JsonElement Data)> RunAsync(Solution solution, params string[] arguments)
    {
        await using var output = new StringWriter();
        await using var error = new StringWriter();
        var exit = await CliApplication.RunAsync(["warnings", "--json", .. arguments], output, error, packageSource: null, context.CancellationToken, solution.Host);
        Assert.AreEqual("", error.ToString());
        using var json = JsonDocument.Parse(output.ToString());
        Assert.AreEqual("warnings", json.RootElement.GetProperty("kind").GetString(), output.ToString());
        return (exit, json.RootElement.GetProperty("data").Clone());
    }

    private static (string? Level, string? Code, string? Path)[] Findings(JsonElement data)
        => [.. data.GetProperty("findings").EnumerateArray().Select(finding =>
            (finding.GetProperty("level").GetString(), finding.GetProperty("code").GetString(), finding.GetProperty("path").GetString()))];

    [TestMethod]
    public async Task EveryWayOfTreatingWarningsAsErrors_StillListsEachWarningOfBothProjects()
    {
        // Each of the five properties asks for errors in its own way, and each is undone by one that the command
        // passes: without any one of them a finding below is an error, or App is never compiled.
        var solution = new Solution(context, """
            <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
            <WarningsAsErrors>$(WarningsAsErrors);CS0168</WarningsAsErrors>
            <CodeAnalysisTreatWarningsAsErrors>true</CodeAnalysisTreatWarningsAsErrors>
            <MSBuildTreatWarningsAsErrors>true</MSBuildTreatWarningsAsErrors>
            <MSBuildWarningsAsErrors>CS0168</MSBuildWarningsAsErrors>
            """);
        var (exit, data) = await RunAsync(solution);

        Assert.AreEqual(1, exit);
        Assert.IsTrue(data.GetProperty("build").GetProperty("succeeded").GetBoolean());
        (string?, string?, string?)[] listed =
        [
            ("warning", "CS0168", "Lib/Lib.cs"), ("warning", "CA2200", "Lib/Lib.cs"),
            ("warning", "CS0168", "App/App.cs"), ("warning", "CA2200", "App/App.cs")
        ];
        CollectionAssert.AreEquivalent(listed, Findings(data));
        Assert.AreEqual((0, 4), (data.GetProperty("errors").GetInt32(), data.GetProperty("warnings").GetInt32()));
        Assert.Contains("The solution's own `dotnet build` failed", string.Join('\n', data.GetProperty("notes").EnumerateArray().Select(note => note.GetString())));

        // Nothing stays in place that the repository's next build would find up to date: it still fails.
        Assert.IsEmpty(solution.Outputs());
        var next = await Solution.DotnetAsync(new("dotnet", ["build", Path.Combine(solution.Root, "App.slnx"), "--no-restore", "-nologo", "-v:q", "-tl:off"],
            solution.Root, TimeSpan.FromMinutes(10), new Dictionary<string, string?> { ["DOTNET_CLI_UI_LANGUAGE"] = "en" }), context.CancellationToken);
        Assert.AreNotEqual(0, next.ExitCode);
        Assert.Contains("error CS0168", next.Output);
    }

    [TestMethod]
    public async Task WhatMSBuildRaises_ComesThroughTheLoggerInOnePiece()
    {
        // A target of the solution raises a warning whose message has two lines, and one without an ID. MSBuild's
        // console prints the first as two diagnostics; its logger gets one event with the whole message.
        var solution = new Solution(context, "<NoWarn>$(NoWarn);CS0168;CA2200</NoWarn>", targets: """
            <Target Name="Remind" BeforeTargets="CoreCompile" Condition="'$(MSBuildProjectName)' == 'Lib'">
              <Warning Code="DEMO0001" Text="The first line.%0AThe second line." />
              <Warning Text="A tool said so." />
            </Target>
            """);
        var (exit, data) = await RunAsync(solution);

        Assert.AreEqual(1, exit);
        var findings = data.GetProperty("findings").EnumerateArray().ToArray();
        CollectionAssert.AreEquivalent(new[] { "DEMO0001 Directory.Build.targets:2 The first line.\nThe second line.", " Directory.Build.targets:3 A tool said so." },
            findings.Select(finding => $"{finding.GetProperty("code").GetString()} {finding.GetProperty("path").GetString()}:{finding.GetProperty("line").GetInt32()} {finding.GetProperty("message").GetString()}").ToArray());
        Assert.AreEqual((0, 2), (data.GetProperty("errors").GetInt32(), data.GetProperty("warnings").GetInt32()));

        // The two IDs in NoWarn hide the four findings of the other tests from the build, and the report says so.
        var hidden = data.GetProperty("noWarn").EnumerateArray().ToArray();
        CollectionAssert.AreEqual(new[] { "CA2200", "CS0168" }, hidden.Select(id => id.GetProperty("id").GetString()).ToArray());
        foreach (var id in hidden)
        {
            // Each project is built for one target framework, so there is none to name.
            Assert.AreEqual("""[{"path":"App/App.csproj"},{"path":"Lib/Lib.csproj"}]""", id.GetProperty("projects").GetRawText());
            CollectionAssert.AreEqual(new[] { "Directory.Build.props" }, id.GetProperty("namedIn").EnumerateArray().Select(file => file.GetString()).ToArray());
        }
        Assert.AreEqual(2, data.GetProperty("projects").GetInt32());
        // The real engines took time, and the whole run at least as long as the rebuild.
        var seconds = data.GetProperty("seconds");
        Assert.IsGreaterThan(0.0, seconds.GetProperty("build").GetDouble());
        Assert.IsGreaterThanOrEqualTo(seconds.GetProperty("build").GetDouble(), seconds.GetProperty("total").GetDouble());
    }

    [TestMethod]
    public async Task ARuleSetToErrorInARuleFile_StaysAnErrorAndHidesTheProjectsBehindIt()
    {
        var solution = new Solution(context, "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>",
            "[*.cs]\ndotnet_diagnostic.CA2200.severity = error\n");
        var (exit, data) = await RunAsync(solution);

        Assert.AreEqual(1, exit);
        Assert.IsFalse(data.GetProperty("build").GetProperty("succeeded").GetBoolean());
        // Lib keeps its warning as a warning next to the error. App references Lib and is not compiled.
        (string?, string?, string?)[] listed = [("error", "CA2200", "Lib/Lib.cs"), ("warning", "CS0168", "Lib/Lib.cs")];
        CollectionAssert.AreEquivalent(listed, Findings(data));
        Assert.Contains("the projects that reference it are not compiled", string.Join('\n', data.GetProperty("notes").EnumerateArray().Select(note => note.GetString())));
        Assert.IsEmpty(solution.Outputs());
    }

    [TestMethod]
    public async Task ProjectsTheSolutionDoesNotListOrDoesNotBuild_AreNamedAndJbSkipsTheOnesNotBuilt()
    {
        // App references Lib, which the solution does not list. Demo is listed, but the solution does not build it,
        // and its code does not compile.
        var solution = new Solution(context, "<NoWarn>$(NoWarn);CS0168;CA2200</NoWarn>");
        solution.Write("App.slnx", """<Solution><Project Path="App/App.csproj" /><Project Path="Demo/Demo.csproj"><Build Project="false" /></Project></Solution>""");
        solution.Write("Demo/Demo.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        solution.Write("Demo/Demo.cs", "namespace Demo;\n\npublic static class Broken\n{\n    public static int Fails() => \"not an int\";\n}\n");
        var (exit, data) = await RunAsync(solution, "-c", "Release");

        Assert.AreEqual(0, exit);
        var notes = data.GetProperty("notes").EnumerateArray().Select(note => note.GetString()).ToArray();
        Assert.Contains(note => note!.StartsWith("Rider never inspects Lib/Lib.csproj: the build compiles it, but the solution does not list it", StringComparison.Ordinal), notes);
        Assert.Contains(note => note!.StartsWith("Neither engine judged Demo/Demo.csproj: the solution's build skips it", StringComparison.Ordinal), notes);
        // jb leaves out what the build skips, and Demo was never built.
        Assert.Contains("--exclude=Demo/**", solution.Inspections.Single().Arguments.ToArray());
        Assert.IsFalse(Directory.Exists(Path.Combine(solution.Root, "Demo", "bin")));
        // The solution's build compiles Lib in its own default configuration; jb reads it in Release, which the
        // command builds in place, too. jb loads App by the solution, so its environment carries no configuration.
        Assert.IsTrue(Directory.Exists(Path.Combine(solution.Root, "Lib", "bin", "Debug")));
        Assert.IsTrue(Directory.Exists(Path.Combine(solution.Root, "Lib", "bin", "Release")));
        Assert.IsFalse(solution.Inspections.Single().Environment.ContainsKey("Configuration"));
        // NoWarn is read for the one project that both engines judge.
        Assert.AreEqual(1, data.GetProperty("projects").GetInt32());
        Assert.AreEqual("""[{"path":"App/App.csproj"}]""", data.GetProperty("noWarn")[0].GetProperty("projects").GetRawText());
    }

    [TestMethod]
    public async Task RiderOnly_BuildsInPlaceAsTheRepositoryDoesAndAFailureLeavesNothingUpToDate()
    {
        static bool LeavesWarnings(ProcessRequest request) => request.Arguments.Contains("-p:TreatWarningsAsErrors=false");
        static string[] Builds(Solution solution) => [.. solution.Requests.Where(request => request.Arguments[0] is "restore" or "build" or "clean").Select(request => request.Arguments[0])];

        // Warnings are errors here, and the solution's own build passes: it is restored and built in place once,
        // nothing is rebuilt, and the outputs that build leaves stay.
        var green = new Solution(context, "<TreatWarningsAsErrors>true</TreatWarningsAsErrors><NoWarn>$(NoWarn);CS0168;CA2200</NoWarn>");
        var (exit, data) = await RunAsync(green, "--rider-only");

        Assert.AreEqual(0, exit);
        Assert.AreEqual("pass", data.GetProperty("verdict").GetString());
        var build = data.GetProperty("build");
        Assert.AreEqual("--rider-only", build.GetProperty("notRun").GetString());
        foreach (var result in new[] { "succeeded", "errors", "warnings" }) Assert.IsFalse(build.TryGetProperty(result, out _), result);
        Assert.IsFalse(data.GetProperty("seconds").TryGetProperty("build", out _));
        CollectionAssert.AreEqual(new[] { "restore", "build" }, Builds(green));
        Assert.IsFalse(green.Requests.Any(request => request.Arguments.Contains("--no-incremental") || LeavesWarnings(request)));
        Assert.Contains("--no-build", green.Inspections.Single().Arguments.ToArray());
        Assert.IsNotEmpty(green.Outputs());

        // The same solution with its warnings: its own build stops at the first one, so the build this option
        // relies on has not succeeded. No result, jb does not start, and nothing is compiled with the warning
        // left a warning: the repository's next build fails as before.
        var red = new Solution(context, "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>");
        await using var output = new StringWriter();
        await using var error = new StringWriter();
        var failed = await CliApplication.RunAsync(["warnings", "--rider-only"], output, error, packageSource: null, context.CancellationToken, red.Host);

        Assert.AreEqual(2, failed);
        Assert.AreEqual("", output.ToString());
        Assert.Contains("error [build-failed]", error.ToString());
        Assert.Contains("run `ref warnings` without --rider-only to list the build's findings.", error.ToString());
        Assert.Contains("error CS0168", error.ToString());
        CollectionAssert.AreEqual(new[] { "restore", "build" }, Builds(red));
        Assert.IsFalse(red.Requests.Any(LeavesWarnings));
        Assert.IsEmpty(red.Inspections);
        Assert.IsEmpty(red.Outputs());
        var next = await Solution.DotnetAsync(new("dotnet", ["build", Path.Combine(red.Root, "App.slnx"), "--no-restore", "-nologo", "-v:q", "-tl:off"],
            red.Root, TimeSpan.FromMinutes(10), new Dictionary<string, string?> { ["DOTNET_CLI_UI_LANGUAGE"] = "en" }), context.CancellationToken);
        Assert.AreNotEqual(0, next.ExitCode);
        Assert.Contains("error CS0168", next.Output);
    }

    [TestMethod]
    [DoNotParallelize] // Sets a variable of this process, which the processes of other tests would inherit.
    public async Task AnInheritedRollForward_ReachesNoProcessTheCommandStarts()
    {
        // Fallout's command line starts a build with DOTNET_ROLL_FORWARD=Major, and jb 2026.3.1 failed under it at
        // startup on a runner with the .NET 8 and 9 runtimes (exit 134, Paperless, 2026-12-11).
        var rollForward = Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD");
        var probe = Environment.GetEnvironmentVariable("REFTRACE_INHERITED_PROBE");
        Environment.SetEnvironmentVariable("DOTNET_ROLL_FORWARD", "Major");
        Environment.SetEnvironmentVariable("REFTRACE_INHERITED_PROBE", "kept");
        try
        {
            var solution = new Solution(context, "<NoWarn>$(NoWarn);CS0168;CA2200</NoWarn>");
            var (exit, _) = await RunAsync(solution);

            Assert.AreEqual(0, exit);
            var variables = solution.JbEnvironment!.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            Assert.IsFalse(variables.Any(line => line.StartsWith("DOTNET_ROLL_FORWARD=", StringComparison.OrdinalIgnoreCase)), solution.JbEnvironment);
            // What else the command's process has is still inherited.
            Assert.Contains("REFTRACE_INHERITED_PROBE=kept", variables);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_ROLL_FORWARD", rollForward);
            Environment.SetEnvironmentVariable("REFTRACE_INHERITED_PROBE", probe);
        }
    }
}
