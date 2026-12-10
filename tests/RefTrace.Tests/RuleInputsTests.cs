using System.Collections.Concurrent;
using System.Text.Json;
using RefTrace.Build;
using RefTrace.Core;

namespace RefTrace.Tests;

// The key that says whether jb's cache still belongs to the rules of a solution.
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
        public ConcurrentQueue<IReadOnlyList<string>> Evaluations { get; } = [];

        public string Write(string name, string text)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        public Task<string> KeyAsync(string? configuration = null) => RuleInputs.KeyAsync(Target, Root, configuration, (executable, arguments, _) =>
        {
            Assert.AreEqual("dotnet", executable);
            Evaluations.Enqueue(arguments);
            if (EvaluationFails) return Task.FromResult(new ProcessResult(1, "", "error MSB4025: The project file could not be loaded."));
            var inner = arguments.Any(argument => argument.StartsWith("-p:TargetFramework=", StringComparison.Ordinal));
            return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(new
            {
                Properties = new { ProjectAssetsFile = AssetsFile ?? "", TargetFramework = inner ? "net11.0" : TargetFramework, TargetFrameworks },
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
    public async Task Evaluation_AsksEachDotNetProjectAndEachTargetFrameworkOfAMultiTargetedOne()
    {
        var solution = new Solution(context);
        await solution.KeyAsync("Release");
        var evaluation = solution.Evaluations.Single();
        CollectionAssert.AreEqual(new[] { "msbuild", Path.Combine(solution.Root, "src", "App", "App.csproj") }, evaluation.Take(2).ToArray());
        CollectionAssert.IsSubsetOf(new[] { "-getItem:EditorConfigFiles", "-getItem:GlobalAnalyzerConfigFiles", "-getProperty:ProjectAssetsFile", "-p:Configuration=Release" }, evaluation.ToArray());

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
        CollectionAssert.AreEqual(new[] { Path.Combine(solution.Root, "lib", "Lib.fsproj"), Path.Combine(solution.Root, "src", "App", "App.csproj") }, RuleInputs.Projects(solution.Target).ToArray());

        solution.EvaluationFails = true;
        var failed = await Assert.ThrowsExactlyAsync<InspectionException>(() => solution.KeyAsync());
        Assert.AreEqual("evaluation-failed", failed.Code);
        Assert.Contains("MSB4025", failed.Message);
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
}
