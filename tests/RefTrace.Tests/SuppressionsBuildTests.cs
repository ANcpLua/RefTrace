using System.Collections.Concurrent;
using System.Text.Json;
using RefTrace.Build;
using RefTrace.Cli;
using RefTrace.Core;

namespace RefTrace.Tests;

// `ref suppressions` with the real dotnet, jb replaced by its recorded report (Recorded/suppressions): what the SDK
// that builds this repository writes into the compiler's SARIF log for each form of suppression, and what the
// command makes of it.
[TestClass]
public sealed class SuppressionsBuildTests(TestContext context)
{
    // A library built for two target frameworks with the trim analyzer on, with one suppression of each form and
    // category, a shared rule set in a folder outside the solution's, and a cache inside it whose name has a comma
    // and a semicolon, which MSBuild and the compiler take for separators.
    private sealed class Sample
    {
        public Sample(TestContext context)
        {
            var folder = PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "suppressions-" + Guid.NewGuid().ToString("N"))).FullName);
            Root = Directory.CreateDirectory(Path.Combine(folder, "repo")).FullName;
            var set = Path.Combine(folder, "set", "Rules.globalconfig");
            Directory.CreateDirectory(Path.GetDirectoryName(set)!);
            File.WriteAllText(set, """
                is_global = true
                global_level = 11
                dotnet_diagnostic.CA1822.severity = warning
                resharper_redundant_cast_highlighting = warning
                """);
            // Its own files, so that nothing of the repository these tests run in reaches the build.
            Write("global.json", """{ "sdk": { "version": "11.0.101", "rollForward": "latestFeature" } }""");
            Write("Directory.Build.props", $"""<Project><ItemGroup><GlobalAnalyzerConfigFiles Include="{set}" /></ItemGroup></Project>""");
            Write("Directory.Build.targets", "<Project />");
            Write("Directory.Packages.props", "<Project />");
            Write(".editorconfig", """
                root = true

                [Lib/Lowered.cs]
                dotnet_diagnostic.CA1822.severity = none
                # refactor until https://github.com/example/lib/pull/42: the members become static
                resharper_redundant_cast_highlighting = none
                """);
            Write("Sample.slnx", """<Solution><Project Path="Lib/Lib.csproj" /></Solution>""");
            Write("Lib/Lib.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFrameworks>net11.0;net10.0</TargetFrameworks>
                    <Nullable>enable</Nullable>
                    <IsTrimmable>true</IsTrimmable>
                    <!-- refactor: the field goes once Worker reads its own state -->
                    <NoWarn>$(NoWarn);CS0169</NoWarn>
                    <NoWarn>$(NoWarn);CS0649</NoWarn>
                    <NoWarn Condition="'$(OS)' == 'Plan9'">$(NoWarn);CA1050</NoWarn>
                    <NoWarn>$(NoWarn);NU1903</NoWarn>
                  </PropertyGroup>
                  <ItemGroup>
                    <Compile Remove="NotCompiled/**" />
                  </ItemGroup>
                </Project>
                """);
            Write("Lib/Worker.cs", """
                using System.Diagnostics.CodeAnalysis;

                namespace Lib;

                public partial class Worker
                {
                    private int _unused;

                    public static int Locals()
                    {
                #pragma warning disable CS0168 // unavoidable until no net10.0: an example that net10.0 needs
                        int unused;
                #pragma warning restore CS0168
                #pragma warning disable CS0219
                        var used = 2;
                        return used;
                #pragma warning restore CS0219
                    }

                    [SuppressMessage("Performance", "CA1822", Justification = "refactor until https://github.com/example/lib/issues/40: Run becomes static with its callers")]
                    public int Run() => 1;

                    [SuppressMessage("Performance", "CA1822")]
                    public static int AlreadyStatic() => 2;

                    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "unavoidable until Some.Package > 1.0.0: its API has no annotations")]
                    public static object? Load() => Reflective();

                    [RequiresUnreferencedCode("Reads types by name.")]
                    public static object? Reflective() => System.Type.GetType("Lib.Worker");

                    public static int Casts()
                    {
                        // ReSharper disable once RedundantCast // fixture: the cast is the input the tests read
                        var a = (int)3;
                        // ReSharper disable once RedundantCast
                        var b = 4;
                        return a + b;
                    }
                }

                [SuppressMessage("Performance", "CA1822", Justification = "unavoidable until https://github.com/example/lib/issues/12: the partial part is generated")]
                public partial class Parts
                {
                }

                """);
            Write("Lib/Parts.cs", "namespace Lib;\n\npublic partial class Parts\n{\n    public int Instance() => 3;\n}\n");
            Write("Lib/Lowered.cs", "namespace Lib;\n\npublic class Lowered\n{\n    public int Instance() => (int)5;\n}\n");
            Write("Lib/GlobalSuppressions.cs", """
                using System.Diagnostics.CodeAnalysis;

                [assembly: SuppressMessage("Performance", "CA1822", Scope = "member", Target = "~M:Lib.Global.Run~System.Int32")]
                """);
            Write("Lib/Global.cs", "namespace Lib;\n\npublic class Global\n{\n    public int Run() => 4;\n}\n");
            Write("Lib/Generated.g.cs", "#pragma warning disable CS0612\nnamespace Lib;\n\ninternal static class Generated\n{\n}\n");
            Write("Lib/NotCompiled/Sample.cs", "#pragma warning disable CS0168\n");
            Write("eng/accepted-warnings.json", """
                {
                  "accepted": [
                    { "code": "IL2104", "assembly": "Some.Package", "package": "Some.Package", "version": "1.0.0", "reason": "The package's assembly has no trim annotations." }
                  ]
                }
                """);
        }

        public string Root { get; }
        private string Cache => Path.Combine(Root, ".cache, of;tests");
        public ConcurrentQueue<ProcessRequest> Inspections { get; } = [];
        // What the copy holds when jb is asked to inspect it.
        public string? CopiedWorker { get; private set; }
        public string? CopiedRules { get; private set; }
        // Other files of the copy, by their path, as bytes; read when jb is asked to inspect it.
        public Dictionary<string, byte[]> Copied { get; } = new(StringComparer.Ordinal);
        public Func<Uri, string> Issues { get; set; } = _ => throw new AssertFailedException("No issue tracker is asked without --online.");
        // Git as it is, for a sample that is a repository of its own; else Git finds none, or with NoGit is not there.
        public bool RealGit { get; init; }
        public bool NoGit { get; init; }
        public string? SdkVersionOverride { get; init; }

        public void Write(string name, string text)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        public MachineHost Host => new()
        {
            Run = RunAsync, CacheDirectory = Cache, RiderApps = [], CurrentDirectory = Root,
            IssueApi = (uri, _) => Task.FromResult(Issues(uri))
        };

        // The files of the solution, without build output and the cache.
        public string[] Files() => [.. Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
            .Where(path => !path.StartsWith(Cache, StringComparison.Ordinal) && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(Root, path).Replace('\\', '/')).Order(StringComparer.Ordinal)];

        private async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken token)
        {
            var arguments = request.Arguments;
            if (arguments is ["--version"] && SdkVersionOverride is not null) return new(0, SdkVersionOverride + "\n", "");
            if (arguments is ["tool", "list", ..])
                return new(0, JsonSerializer.Serialize(new
                {
                    version = 1,
                    data = new[] { new { packageId = "jetbrains.resharper.globaltools", version = "2026.3.1", commands = new[] { "jb" }, manifest = Path.Combine(Root, "dotnet-tools.json") } }
                }), "");
            // The folder lies in this repository's build output, which Git ignores; outside a repository Git fails.
            if (request.Executable == "git" && NoGit) throw new System.ComponentModel.Win32Exception(2, "No such file or directory");
            if (request.Executable == "git" && !RealGit) return new(128, "", "fatal: not a git repository");
            if (!arguments.Contains("inspectcode"))
            {
                // Without worker processes that stay behind and keep a folder of the test open.
                Dictionary<string, string?> environment = new(request.Environment, StringComparer.Ordinal) { ["MSBUILDDISABLENODEREUSE"] = "1" };
                return await ProcessCapture.RunAsync(request.Executable, request.Arguments, request.Directory, request.Timeout, token, environment, timeProvider: Host.Time);
            }
            Inspections.Enqueue(request);
            CopiedWorker = await File.ReadAllTextAsync(Path.Combine(request.Directory, "Lib", "Worker.cs"), token);
            CopiedRules = await File.ReadAllTextAsync(Path.Combine(request.Directory, ".editorconfig"), token);
            foreach (var name in (string[])["Lib/Latin.cs", "Lib/Strings.cs"])
                if (File.Exists(Path.Combine(request.Directory, name))) Copied[name] = await File.ReadAllBytesAsync(Path.Combine(request.Directory, name), token);
            var output = arguments.Single(argument => argument.StartsWith("--output=", StringComparison.Ordinal))["--output=".Length..];
            var recorded = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Recorded", "suppressions", "copy.jb.sarif"), token);
            await File.WriteAllTextAsync(output, recorded.Replace("file:///repo/", new Uri(request.Directory + Path.DirectorySeparatorChar).AbsoluteUri, StringComparison.Ordinal), token);
            return new(0, "", "");
        }
    }

    private async Task<(int Exit, string Output)> RunAsync(Sample sample, params string[] arguments)
    {
        await using var output = new StringWriter();
        await using var error = new StringWriter();
        var exit = await CliApplication.RunAsync(["suppressions", .. arguments], output, error, packageSource: null, context.CancellationToken, sample.Host);
        Assert.AreEqual("", error.ToString(), output.ToString());
        return (exit, output.ToString());
    }

    private static Dictionary<string, JsonElement> Rows(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.AreEqual("suppressions", document.RootElement.GetProperty("kind").GetString(), json);
        return document.RootElement.GetProperty("data").GetProperty("suppressions").EnumerateArray()
            .ToDictionary(row => $"{row.GetProperty("path").GetString()}:{row.GetProperty("line").GetInt32()} {row.GetProperty("id").GetString()}", row => row.Clone());
    }

    private static string Summary(JsonElement row)
        => $"{row.GetProperty("category").GetString()} {(row.TryGetProperty("silences", out var silences) ? silences.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture) : "-")}"
            + (row.TryGetProperty("unmeasured", out var why) ? " not measured: " + why.GetString() : "");

    [TestMethod]
    public async Task OneBuild_MeasuresPragmasAttributesAndNoWarn_AndNamesEachCategory()
    {
        var sample = new Sample(context);
        var before = sample.Files();
        var (exit, output) = await RunAsync(sample, "--json");

        Assert.AreEqual(1, exit, output);
        var rows = Rows(output);
        var expected = new Dictionary<string, string>
        {
            // The compiler names what a #pragma silences; both target frameworks report it, and it counts once.
            ["Lib/Worker.cs:11 CS0168"] = "unavoidable 1",
            ["Lib/Worker.cs:14 CS0219"] = "dead 0",
            ["Lib/Worker.cs:20 CA1822"] = "refactor 1",
            ["Lib/Worker.cs:23 CA1822"] = "dead 0",
            // The trim analyzer runs, so the IL suppression is measured; nothing resolves Some.Package.
            ["Lib/Worker.cs:26 IL2026"] = "ready 1",
            // Not measured without --measure; a fixture is kept all the same.
            ["Lib/Worker.cs:34 RedundantCast"] = "fixture - not measured: --measure removes them in a copy and runs the build and Rider there",
            ["Lib/Worker.cs:36 RedundantCast"] = "unannotated - not measured: --measure removes them in a copy and runs the build and Rider there",
            // An attribute on one part of a partial type silences what the other part reports.
            ["Lib/Worker.cs:42 CA1822"] = "unavoidable 1",
            ["Lib/GlobalSuppressions.cs:3 CA1822"] = "fixable 1",
            // A refactor that names no issue or pull request is no annotation.
            ["Lib/Lib.csproj:7 CS0169"] = "fixable 1",
            ["Lib/Lib.csproj:8 CS0649"] = "dead 0",
            // Its Condition does not hold, so it silences nothing here and can elsewhere: not measured, and it fails.
            ["Lib/Lib.csproj:9 CA1050"] = "unannotated - not measured: no project of the build has this ID in NoWarn: a Condition that does not hold here, or a project the build does not compile",
            // NuGet's audit is off in the measuring build.
            ["Lib/Lib.csproj:10 NU1903"] = "unannotated - not measured: NuGet's audit IDs, which the measuring build switches off (NuGetAudit=false)",
            [".editorconfig:4 CA1822"] = "unannotated - not measured: --measure removes them in a copy and runs the build and Rider there",
            [".editorconfig:6 redundant_cast"] = "refactor - not measured: --measure removes them in a copy and runs the build and Rider there",
            ["eng/accepted-warnings.json:3 IL2104"] = "ready - not measured: lines of a step after the build, such as a publish",
            // Generated code and files no build compiles fail like any other (fail closed).
            ["Lib/Generated.g.cs:1 CS0612"] = "dead 0",
            ["Lib/NotCompiled/Sample.cs:1 CS0168"] = "unannotated - not measured: no build of the solution compiles this file"
        };
        CollectionAssert.AreEquivalent(expected.Keys.ToArray(), rows.Keys.ToArray());
        foreach (var (place, summary) in expected) Assert.AreEqual(summary, Summary(rows[place]), place);

        var parts = rows["Lib/Worker.cs:42 CA1822"];
        Assert.AreEqual("Lib/Parts.cs:5 CA1822 warning", string.Join(", ", parts.GetProperty("silenced").EnumerateArray()
            .Select(finding => $"{finding.GetProperty("path").GetString()}:{finding.GetProperty("line").GetInt32()} {finding.GetProperty("code").GetString()} {finding.GetProperty("level").GetString()}")));
        Assert.AreEqual("unchecked", parts.GetProperty("triggers")[0].GetProperty("state").GetString());
        Assert.AreEqual("built for net10.0, net11.0", rows["Lib/Worker.cs:11 CS0168"].GetProperty("triggers")[0].GetProperty("detail").GetString());
        // Some.Package is no package of the project that compiles Worker.cs.
        StringAssert.StartsWith(rows["Lib/Worker.cs:26 IL2026"].GetProperty("triggers")[0].GetProperty("detail").GetString(), "no project that the suppression belongs to resolves Some.Package");
        // NoWarn reaches the whole project, and what it silences sits on one line.
        var noWarn = rows["Lib/Lib.csproj:7 CS0169"];
        Assert.Contains("names the issue or pull request", noWarn.GetProperty("problem").GetString()!);
        Assert.AreEqual(("place", "`#pragma warning disable CS0169` above Lib/Worker.cs:7 and `#pragma warning restore CS0169` after it (one place)"),
            (noWarn.GetProperty("scope").GetString(), noWarn.GetProperty("narrower").GetString()));
        // Outside a Git repository there is no default branch to compare with.
        using (var document = JsonDocument.Parse(output))
            Assert.AreEqual("the solution's folder is in no Git repository", document.RootElement.GetProperty("data").GetProperty("baseProblem").GetString());
        // The run writes nothing into the solution beyond the build output of its build in place.
        CollectionAssert.AreEqual(before, sample.Files());
    }

    [TestMethod]
    public async Task Measure_RemovesReSharperCommentsAndLoweredKeysInACopy_AndLeavesTheSolutionAsItWas()
    {
        var sample = new Sample(context);
        var worker = await File.ReadAllTextAsync(Path.Combine(sample.Root, "Lib", "Worker.cs"), context.CancellationToken);
        var (exit, output) = await RunAsync(sample, "--measure", "--json");

        Assert.AreEqual(1, exit, output);
        var rows = Rows(output);
        Assert.AreEqual("fixture 1", Summary(rows["Lib/Worker.cs:34 RedundantCast"]));
        Assert.AreEqual(("fixture", "the cast is the input the tests read", 0),
            (rows["Lib/Worker.cs:34 RedundantCast"].GetProperty("kind").GetString(), rows["Lib/Worker.cs:34 RedundantCast"].GetProperty("reason").GetString(),
                rows["Lib/Worker.cs:34 RedundantCast"].GetProperty("triggers").GetArrayLength()));
        Assert.AreEqual("dead 0", Summary(rows["Lib/Worker.cs:36 RedundantCast"]));
        // The copy's build reports CA1822 in the file the key lowers it for, and jb the cast.
        Assert.AreEqual("fixable 1", Summary(rows[".editorconfig:4 CA1822"]));
        Assert.AreEqual("refactor 1", Summary(rows[".editorconfig:6 redundant_cast"]));
        Assert.AreEqual("Lib/Lowered.cs", rows[".editorconfig:6 redundant_cast"].GetProperty("silenced")[0].GetProperty("path").GetString());
        // Each key lowers its rule for one file and silences one line of it.
        Assert.AreEqual("`#pragma warning disable CA1822` above Lib/Lowered.cs:5 and `#pragma warning restore CA1822` after it (one place)",
            rows[".editorconfig:4 CA1822"].GetProperty("narrower").GetString());
        Assert.AreEqual("`// ReSharper disable once RedundantCast` above Lib/Lowered.cs:5 (one place)",
            rows[".editorconfig:6 redundant_cast"].GetProperty("narrower").GetString());

        // In the copy the comments and keys are gone and every line kept its number; the solution keeps them.
        var copied = sample.CopiedWorker!.ReplaceLineEndings("\n").Split('\n');
        Assert.AreEqual(("        //", "        //"), (copied[33], copied[35]));
        Assert.HasCount(worker.ReplaceLineEndings("\n").Split('\n').Length, copied);
        StringAssert.Contains(sample.CopiedRules!, "# dotnet_diagnostic.CA1822.severity = none");
        Assert.AreEqual(worker, await File.ReadAllTextAsync(Path.Combine(sample.Root, "Lib", "Worker.cs"), context.CancellationToken));
        Assert.HasCount(1, sample.Inspections);
    }

    [TestMethod]
    public async Task Gate_PrintsWhatFailsThenWhatIsKept_AndOnlineChecksTheIssue()
    {
        // Issue 12 does not exist, pull request 42 is merged, issue 40 is open.
        var sample = new Sample(context)
        {
            Issues = uri => uri.ToString() switch
            {
                "https://api.github.com/repos/example/lib/issues/12" => throw new InspectionException(IssueTrackers.NotFound, "the tracker knows no such issue (HTTP 404)"),
                "https://api.github.com/repos/example/lib/issues/42" => """{"state":"closed"}""",
                _ => """{"state":"open"}"""
            }
        };
        var (exit, output) = await RunAsync(sample, "--gate", "--online");

        Assert.AreEqual(1, exit, output);
        var lines = output.ReplaceLineEndings("\n").Split('\n');
        Assert.AreEqual("ref suppressions --gate --online  repo/Sample.slnx", lines[0]);
        string[] gate = [.. lines.Where(line => line.Contains(": ", StringComparison.Ordinal) && line.Contains("  [", StringComparison.Ordinal))];
        CollectionAssert.AreEqual(new[]
        {
            ".editorconfig:4: unannotated CA1822:",
            // The pull request is merged, so the refactor is done or dropped, and the key can go.
            ".editorconfig:6: ready redundant_cast:",
            "Lib/Generated.g.cs:1: dead CS0612:",
            "Lib/GlobalSuppressions.cs:3: fixable CA1822:", "Lib/Lib.csproj:7: fixable CS0169:", "Lib/Lib.csproj:8: dead CS0649:", "Lib/Lib.csproj:9: unannotated CA1050:",
            "Lib/Lib.csproj:10: unannotated NU1903:", "Lib/NotCompiled/Sample.cs:1: unannotated CS0168:",
            "Lib/Worker.cs:14: dead CS0219:", "Lib/Worker.cs:23: dead CA1822:", "Lib/Worker.cs:26: ready IL2026:",
            "Lib/Worker.cs:36: unannotated RedundantCast:",
            // The issue does not exist, so the annotation is none.
            "Lib/Worker.cs:42: fixable CA1822:", "eng/accepted-warnings.json:3: ready IL2104:",
            "Lib/Worker.cs:11: kept unavoidable CS0168:", "Lib/Worker.cs:20: kept refactor CA1822:", "Lib/Worker.cs:34: kept fixture RedundantCast:"
        }, gate.Select(line => line[..(line.IndexOf(": ", line.IndexOf(": ", StringComparison.Ordinal) + 2, StringComparison.Ordinal) + 1)]).ToArray(), output);
        Assert.Contains("[fixture: the cast is the input the tests read]", output);
        Assert.Contains("fixture      kept for good: the construct it keeps is input the tests read on purpose", lines);
        Assert.Contains("[met: https://github.com/example/lib/pull/42 (closed)]", output);
        Assert.Contains("[silences 1: CA1822 at Lib/Parts.cs:5; https://github.com/example/lib/issues/12 names no issue or pull request: the tracker knows no such issue (HTTP 404)]", output);
        Assert.Contains("[refactor until https://github.com/example/lib/issues/40 (not-met): Run becomes static with its callers; silences 1: CA1822 at Lib/Worker.cs:21]", output);
        // One line for each class the lines name: what it means and what to do next.
        Assert.Contains("dead         silences nothing: remove it", lines);
        Assert.Contains("annotate     " + "unavoidable until <trigger>: <reason>   or   refactor until <issue or pull request URL>: <change>   or   fixture: <what the tests read>", lines);
        Assert.Contains("[silences nothing; generated code: a regeneration can write it again]", output);
        Assert.AreEqual("FAIL  15 suppressions to remove, fix or annotate: 4 dead, 3 fixable, 5 unannotated, 3 ready", lines.Last(line => line.Length != 0));
    }

    [TestMethod]
    public async Task UnreadSuppressions_FailAsUnmatched_AndAliasesAreRead()
    {
        var sample = new Sample(context);
        // A check ID in a constant, which RefTrace does not read, and the attribute under an alias, which it does.
        sample.Write("Lib/Constant.cs", "using System.Diagnostics.CodeAnalysis;\nnamespace Lib;\npublic class Constant\n{\n    private const string Rule = \"CA1822\";\n"
            + "    [SuppressMessage(\"Performance\", Rule)]\n    public int Run() => 6;\n}\n");
        sample.Write("Lib/Alias.cs", "using SM = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;\nnamespace Lib;\npublic class Alias\n{\n"
            + "    [SM(\"Performance\", \"CA1822\")]\n    public int Run() => 7;\n}\n");
        // What the run did not execute: an analyzer no project has, and code an #if leaves out of this build.
        sample.Write("Lib/Branches.cs", "using System.Diagnostics.CodeAnalysis;\nnamespace Lib;\npublic static class Branches\n{\n"
            + "    [SuppressMessage(\"Other\", \"ZZ9999\")]\n    public static int One() => 1;\n"
            + "#pragma warning disable CS0618\n#if NEVER_DEFINED\n    public static int Two() => 2;\n#endif\n#pragma warning restore CS0618\n}\n");
        var (exit, output) = await RunAsync(sample, "--json");

        Assert.AreEqual(1, exit, output);
        var rows = Rows(output);
        Assert.AreEqual("unannotated - not measured: its check ID is no string literal", Summary(rows["Lib/Constant.cs:6 ?"]));
        // The compiler names the finding as suppressed by an attribute that no row covers: it fails at its own place.
        var unmatched = rows["Lib/Constant.cs:7 CA1822"];
        Assert.AreEqual(("unmatched", "fixable 1", true), (unmatched.GetProperty("form").GetString(), Summary(unmatched), unmatched.GetProperty("fails").GetBoolean()));
        Assert.AreEqual("fixable 1", Summary(rows["Lib/Alias.cs:5 CA1822"]));
        // Not measured, never dead.
        StringAssert.StartsWith(Summary(rows["Lib/Branches.cs:5 ZZ9999"]), "unannotated - not measured: no analyzer of this build reports ZZ9999");
        Assert.AreEqual("unannotated - not measured: it reaches #if code, which another configuration or target framework can compile otherwise",
            Summary(rows["Lib/Branches.cs:7 CS0618"]));
    }

    [TestMethod]
    public async Task Measure_CommentsOutOnlyTheComment_AndLeavesAFileItCannotWriteBackExactly()
    {
        var sample = new Sample(context);
        // A string that reads like a ReSharper comment before the real one, and a file in Latin-1, which is no UTF-8.
        sample.Write("Lib/Strings.cs", "namespace Lib;\r\n\r\npublic static class Strings\r\n{\r\n"
            + "    public static int Size() { var text = \"// ReSharper disable once X\"; return text.Length; } // ReSharper disable once RedundantCast\r\n}\r\n");
        byte[] latin = [.. "namespace Lib;\n// caf"u8, 0xE9, .. "\n// ReSharper disable once RedundantCast\npublic static class Latin { public static int Two() => (int)2; }\n"u8];
        await File.WriteAllBytesAsync(Path.Combine(sample.Root, "Lib", "Latin.cs"), latin, context.CancellationToken);
        var (exit, output) = await RunAsync(sample, "--measure", "--json");

        Assert.AreEqual(1, exit, output);
        Assert.AreEqual("namespace Lib;\r\n\r\npublic static class Strings\r\n{\r\n"
            + "    public static int Size() { var text = \"// ReSharper disable once X\"; return text.Length; } //\r\n}\r\n", System.Text.Encoding.UTF8.GetString(sample.Copied["Lib/Strings.cs"]));
        CollectionAssert.AreEqual(latin, sample.Copied["Lib/Latin.cs"]);
        StringAssert.StartsWith(Summary(Rows(output)["Lib/Latin.cs:3 RedundantCast"]), "unannotated - not measured: --measure could not comment it out in the copy");
    }

    [TestMethod]
    public async Task Measure_WhoseCopyFailsToBuild_LeavesWhatItCommentedOutNotMeasured()
    {
        var sample = new Sample(context);
        // A build that checks its rule file, as ANcpLua.Analyzers checks a generated one, fails on the copy's edit.
        sample.Write("Directory.Build.targets", """
            <Project>
              <Target Name="RulesUnchanged" BeforeTargets="CoreCompile">
                <Error Condition="$([System.IO.File]::ReadAllText('$(MSBuildThisFileDirectory).editorconfig').Contains('# dotnet_diagnostic'))" Text="The rule file changed." />
              </Target>
            </Project>
            """);
        var (exit, output) = await RunAsync(sample, "--measure", "--json");

        Assert.AreEqual(1, exit, output);
        var rows = Rows(output);
        StringAssert.StartsWith(Summary(rows[".editorconfig:4 CA1822"]), "unannotated - not measured: the copy's build failed with them commented out: ");
        StringAssert.Contains(Summary(rows["Lib/Worker.cs:34 RedundantCast"]), "The rule file changed.");
        Assert.IsEmpty(sample.Inspections);
    }

    [TestMethod]
    public async Task GitThatCannotRun_LeavesTheReport_WithoutTheComparison()
    {
        var (exit, output) = await RunAsync(new Sample(context) { NoGit = true }, "--json");

        Assert.AreEqual(1, exit, output);
        using var document = JsonDocument.Parse(output);
        var data = document.RootElement.GetProperty("data");
        StringAssert.StartsWith(data.GetProperty("baseProblem").GetString(), "git could not run: ");
        Assert.AreEqual(0, data.GetProperty("counts").GetProperty("new").GetInt32());
    }

    [TestMethod]
    public async Task NewSinceTheDefaultBranch_ListsAddedSuppressionsAndNewReasonsFirst()
    {
        var sample = new Sample(context) { RealGit = true };
        sample.Write(".gitignore", ".cache*/\nbin/\nobj/\n");
        async Task Git(params string[] arguments)
        {
            var result = await ProcessCapture.RunAsync("git", ["-c", "user.name=RefTrace", "-c", "user.email=reftrace@example.invalid", "-c", "commit.gpgsign=false", .. arguments],
                sample.Root, TimeSpan.FromMinutes(1), context.CancellationToken, timeProvider: sample.Host.Time);
            Assert.AreEqual(0, result.ExitCode, result.Error);
        }
        await Git("init", "-q", "-b", "main");
        await Git("add", "-A");
        await Git("commit", "-q", "--no-verify", "-m", "base");
        await Git("checkout", "-q", "-b", "work");
        // A new attribute in a file Git does not track yet, a new ID next to an old one in NoWarn and in a #pragma, a new
        // reason for an old #pragma, and a file that moved with its attribute.
        sample.Write("Lib/Added.cs", "using System.Diagnostics.CodeAnalysis;\n\nnamespace Lib;\n\npublic class Added\n{\n    [SuppressMessage(\"Performance\", \"CA1822\")]\n    public int Run() => 1;\n}\n");
        var project = Path.Combine(sample.Root, "Lib", "Lib.csproj");
        await File.WriteAllTextAsync(project, (await File.ReadAllTextAsync(project, context.CancellationToken)).Replace("$(NoWarn);CS0649<", "$(NoWarn);CS0649;CS0414<", StringComparison.Ordinal), context.CancellationToken);
        var worker = Path.Combine(sample.Root, "Lib", "Worker.cs");
        await File.WriteAllTextAsync(worker, (await File.ReadAllTextAsync(worker, context.CancellationToken))
            .Replace("an example that net10.0 needs", "only net10.0 has the obsolete overload", StringComparison.Ordinal)
            .Replace("#pragma warning disable CS0219", "#pragma warning disable CS0219, CS0162", StringComparison.Ordinal), context.CancellationToken);
        Directory.CreateDirectory(Path.Combine(sample.Root, "Lib", "Assembly"));
        await Git("mv", "Lib/GlobalSuppressions.cs", "Lib/Assembly/GlobalSuppressions.cs");
        await Git("commit", "-q", "--no-verify", "-am", "work");
        // A file moved without Git: a deletion and an untracked file.
        Directory.CreateDirectory(Path.Combine(sample.Root, "Lib", "Gen"));
        File.Move(Path.Combine(sample.Root, "Lib", "Generated.g.cs"), Path.Combine(sample.Root, "Lib", "Gen", "Generated.g.cs"));

        var (exit, output) = await RunAsync(sample, "--gate");

        Assert.AreEqual(1, exit, output);
        var lines = output.ReplaceLineEndings("\n").Split('\n');
        StringAssert.Matches(lines.Single(line => line.StartsWith("  new since", StringComparison.Ordinal)), new System.Text.RegularExpressions.Regex(@"^  new since          main \(merge base [0-9a-f]{12}\): 4 suppressions$"), output);
        Assert.Contains(line => line.StartsWith("Lib/Added.cs:7: new fixable CA1822:", StringComparison.Ordinal), lines);
        // The other ID on the line is the one it was.
        Assert.Contains(line => line.StartsWith("Lib/Lib.csproj:8: new dead CS0414:", StringComparison.Ordinal), lines);
        Assert.Contains(line => line.StartsWith("Lib/Lib.csproj:8: dead CS0649:", StringComparison.Ordinal), lines);
        Assert.Contains(line => line.StartsWith("Lib/Worker.cs:14: new dead CS0162:", StringComparison.Ordinal), lines);
        Assert.Contains(line => line.StartsWith("Lib/Worker.cs:14: dead CS0219:", StringComparison.Ordinal), lines);
        // A moved file brings its suppressions along; they are not new.
        Assert.Contains(line => line.StartsWith("Lib/Assembly/GlobalSuppressions.cs:3: fixable CA1822:", StringComparison.Ordinal), lines);
        Assert.Contains(line => line.StartsWith("Lib/Gen/Generated.g.cs:1: dead CS0612:", StringComparison.Ordinal), lines);
        // A kept one with a new reason comes before the kept ones the branch did not touch.
        var kept = lines.Where(line => line.Contains(": kept ", StringComparison.Ordinal)).ToArray();
        StringAssert.StartsWith(kept[0], "Lib/Worker.cs:11: kept new unavoidable CS0168:");
        Assert.Contains("new          added or given a new reason since main: review it first", lines);
        StringAssert.EndsWith(lines.Last(line => line.Length != 0), "; 4 new since main");
    }

    [TestMethod]
    public async Task SdkRollForward_IsShownInHeaderWithoutContradictionOrDuplicateNote()
    {
        var sample = new Sample(context) { SdkVersionOverride = "11.0.199" };

        var (_, output) = await RunAsync(sample);

        Assert.Contains("  dotnet build       SDK 11.0.199 (global.json pins 11.0.101)  (", output);
        Assert.DoesNotContain("pinned by global.json", output);
        Assert.DoesNotContain("dotnet selected 11.0.199", output);

        var (_, jsonOutput) = await RunAsync(sample, "--json");
        using var document = JsonDocument.Parse(jsonOutput);
        var data = document.RootElement.GetProperty("data");
        Assert.AreEqual(("11.0.199", "global.json", "11.0.101"),
            (data.GetProperty("sdkVersion").GetString(), data.GetProperty("globalJson").GetString(), data.GetProperty("pinnedSdkVersion").GetString()));
        var notes = string.Join('\n', data.GetProperty("notes").EnumerateArray().Select(note => note.GetString()));
        Assert.DoesNotContain("pins SDK", notes);
    }

    [TestMethod]
    public async Task ParentRuleFilesBetweenSolutionAndRepoRoot_AreOwnedAndMeasured()
    {
        var outer = PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "parent-rules-" + Guid.NewGuid().ToString("N"))).FullName);
        var set = Path.Combine(outer, "set", "Rules.globalconfig");
        Directory.CreateDirectory(Path.GetDirectoryName(set)!);
        await File.WriteAllTextAsync(set, "is_global = true\nglobal_level = 11\ndotnet_diagnostic.CA1822.severity = warning\n", context.CancellationToken);

        var repo = Path.Combine(outer, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var root = Path.Combine(repo, "src");
        Directory.CreateDirectory(Path.Combine(root, "Lib"));
        await File.WriteAllTextAsync(Path.Combine(repo, ".editorconfig"), """
            root = true

            [src/Lib/Worker.cs]
            dotnet_diagnostic.CS0168.severity = none
            """, context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(repo, ".globalconfig"), """
            is_global = true
            global_level = 50
            dotnet_diagnostic.CA1822.severity = none
            """, context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "global.json"), """{ "sdk": { "version": "11.0.101", "rollForward": "latestFeature" } }""", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "Directory.Build.props"), $"""<Project><ItemGroup><GlobalAnalyzerConfigFiles Include="{set}" /></ItemGroup></Project>""", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "Directory.Build.targets"), "<Project />", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "Directory.Packages.props"), "<Project />", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "Sample.slnx"), """<Solution><Project Path="Lib/Lib.csproj" /></Solution>""", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "Lib", "Lib.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """, context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "Lib", "Worker.cs"), """
            namespace Lib;

            public class Worker
            {
                public int Run()
                {
                    int unused;
                    return 1;
                }
            }
            """, context.CancellationToken);

        var cache = Path.Combine(outer, "cache");
        var host = new MachineHost
        {
            CacheDirectory = cache,
            RiderApps = [],
            CurrentDirectory = root,
            Run = async (request, token) =>
            {
                var args = request.Arguments;
                var env = new Dictionary<string, string?>(request.Environment, StringComparer.Ordinal) { ["MSBUILDDISABLENODEREUSE"] = "1" };
                return args switch
                {
                    ["tool", "list", ..] => new(0, JsonSerializer.Serialize(new
                    {
                        version = 1,
                        data = new[] { new { packageId = "jetbrains.resharper.globaltools", version = "2026.3.1", commands = new[] { "jb" }, manifest = Path.Combine(root, "dotnet-tools.json") } }
                    }), ""),
                    _ when request.Executable == "git" => new(128, "", "fatal: not a git repository"),
                    _ when args.Contains("inspectcode") => WriteEmptySarif(args),
                    _ => await ProcessCapture.RunAsync(request.Executable, args, request.Directory, request.Timeout, token, env)
                };
            }
        };

        await using var output = new StringWriter();
        await using var error = new StringWriter();
        var exit = await CliApplication.RunAsync(["suppressions", "--measure", "--json"], output, error, packageSource: null, context.CancellationToken, host);

        Assert.AreEqual("", error.ToString(), output.ToString());
        Assert.AreEqual(1, exit, output.ToString());
        var rows = Rows(output.ToString());
        Assert.IsTrue(rows.ContainsKey("../.editorconfig:4 CS0168"), $"Expected parent .editorconfig suppression; got: {string.Join(", ", rows.Keys)}");
        Assert.AreEqual("fixable 1", Summary(rows["../.editorconfig:4 CS0168"]));
        Assert.IsTrue(rows.ContainsKey("../.globalconfig:3 CA1822"), $"Expected parent .globalconfig suppression; got: {string.Join(", ", rows.Keys)}");
        Assert.AreEqual("fixable 1", Summary(rows["../.globalconfig:3 CA1822"]));

        static ProcessResult WriteEmptySarif(IReadOnlyList<string> args)
        {
            var sarifPath = args.Single(a => a.StartsWith("--output=", StringComparison.Ordinal))["--output=".Length..];
            File.WriteAllText(sarifPath, """{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"InspectCode","rules":[]}},"results":[]}]}""");
            return new(0, "", "");
        }
    }
}
