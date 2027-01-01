using System.Text.Json;
using System.Text.Json.Nodes;

namespace RefTrace.Tests;

// `ref why`, `check`, `packages` and `assets` as people type them in a repository: in its root, with several
// projects and frameworks, and with names and patterns that fit only in part.
[TestClass]
public sealed class DependencyCommandTests(TestContext context)
{
    private string Root => context.TestTempDirectory!;

    private Task<(int Exit, string Output, string Error)> Run(params string[] arguments) => Fixtures.RunCliAsync(context, arguments);

    private static string Lines(params string[] lines) => string.Concat(lines.Select(line => line + Environment.NewLine));

    // A project in a folder of its own that was never restored.
    private string Project(string name)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, name)).FullName, name + ".csproj");
        File.WriteAllText(path, "<Project><PropertyGroup><ProjectAssetsFile>project.assets.json</ProjectAssetsFile></PropertyGroup></Project>");
        return path;
    }

    // The same, restored for each target. It depends on the first package of a chain such as "Alpha > Beta", and
    // each package on the next one.
    private string Restored(string name, params (string Target, string[] Chains)[] targets)
    {
        var project = Project(name);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "project.assets.json"), JsonSerializer.Serialize(new
        {
            version = 3,
            targets = targets.ToDictionary(target => target.Target, target => Libraries(target.Chains)),
            libraries = new { },
            projectFileDependencyGroups = targets.Where(target => !target.Target.Contains('/')).ToDictionary(target => target.Target,
                target => target.Chains.Select(chain => chain.Split(" > ")[0] + " >= 1.0.0").Distinct()),
            project = new { restore = new { projectPath = project } }
        }));
        return project;
    }

    private static Dictionary<string, object> Libraries(string[] chains)
    {
        var links = chains.Select(chain => chain.Split(" > ")).ToArray();
        return links.SelectMany(chain => chain).Distinct().ToDictionary(id => id + "/1.0.0", id => (object)new
        {
            type = "package",
            dependencies = links.SelectMany(chain => chain.Zip(chain.Skip(1))).Where(link => link.First == id)
                .Select(link => link.Second).Distinct().ToDictionary(next => next, _ => "1.0.0")
        });
    }

    private string Solution(params string[] projects)
    {
        var path = Path.Combine(Root, "Repository.slnx");
        File.WriteAllText(path, $"<Solution>{string.Concat(projects.Select(name => $"<Project Path=\"{name}/{name}.csproj\" />"))}</Solution>");
        return path;
    }

    private static JsonElement Data(string output, string kind)
    {
        using var json = JsonDocument.Parse(output);
        Assert.AreEqual(kind, json.RootElement.GetProperty("kind").GetString(), output);
        return json.RootElement.GetProperty("data").Clone();
    }

    [TestMethod]
    public async Task Why_InAFolderWithSeveralProjects_ShowsEachPathAndNamesTheOtherProjects()
    {
        var app = Restored("App", ("net11.0", ["Alpha > Beta"]));
        Restored("Lib", ("net8.0", ["Alpha"]));
        Project("Tool");
        var web = Restored("Web", ("net11.0", ["Gamma > Alpha > Beta"]));

        var result = await Run("why", "Beta", Root, "--plain");

        Assert.AreEqual(Lines("App (net11.0)", $"{app} -> Alpha/1.0.0 -> Beta/1.0.0",
            "Web (net11.0)", $"{web} -> Gamma/1.0.0 -> Alpha/1.0.0 -> Beta/1.0.0",
            "Not in: Lib", "Not restored: " + Path.Combine("Tool", "Tool.csproj")), result.Output, result.Error);
        Assert.AreEqual(0, result.Exit);
    }

    [TestMethod]
    public async Task Why_SeveralProjectsInATerminal_HaveAHeadingAndATreeEach()
    {
        Restored("App", ("net11.0", ["Alpha > Beta"]));
        Restored("Lib", ("net8.0", ["Alpha"]));
        Project("Tool");

        var result = await Run("why", "Beta", Root);

        Assert.Contains("App (net11.0)", result.Output, result.Error);
        Assert.Contains("└── Alpha/1.0.0", result.Output);
        Assert.DoesNotContain("project.assets.json", result.Output);
        Assert.Contains("Not in: Lib", result.Output);
        Assert.Contains("Not restored: " + Path.Combine("Tool", "Tool.csproj"), result.Output);
    }

    [TestMethod]
    [DataRow("Beta", "Tool", 0, ArgumentsDisplayName = "One has it, another was never restored")]
    [DataRow("Absent", "Lib", 1, ArgumentsDisplayName = "None has it, all were read")]
    [DataRow("Absent", "Tool", 2, ArgumentsDisplayName = "None has it, another was never restored")]
    public async Task Why_ExitCodeOfASolution_SaysWhetherTheAnswerIsComplete(string package, string second, int exit)
    {
        Restored("App", ("net11.0", ["Alpha > Beta"]));
        Restored("Lib", ("net11.0", ["Alpha"]));
        Project("Tool");
        var solution = Solution("App", second);

        var result = await Run("why", package, solution, "--plain");

        Assert.AreEqual(exit, result.Exit, result.Output + result.Error);
    }

    [TestMethod]
    public async Task Why_JsonOfSeveralProjects_KeepsTheOneReportAndAddsThoseOfEachProject()
    {
        var app = Restored("App", ("net11.0", ["Alpha"]));
        var lib = Restored("Lib", ("net11.0", ["Alpha > Beta"]));
        var tool = Project("Tool");

        var result = await Run("why", "Beta", Root, "--json");

        var data = Data(result.Output, "why");
        Assert.AreEqual(Path.Combine(Root, "Lib", "project.assets.json"), data.GetProperty("sourcePath").GetString());
        Assert.IsTrue(data.GetProperty("trace").GetProperty("found").GetBoolean());
        Assert.AreSequenceEqual([(app, false), (lib, true)], data.GetProperty("reports").EnumerateArray()
            .Select(report => (report.GetProperty("project").GetString(), report.GetProperty("trace").GetProperty("found").GetBoolean())));
        var unread = Assert.ContainsSingle(data.GetProperty("unreadProjects").EnumerateArray());
        Assert.AreEqual("restore-required", unread.GetProperty("code").GetString());
        Assert.AreEqual(tool, unread.GetProperty("input").GetString());
    }

    [TestMethod]
    public async Task Why_JsonOfOneProject_HasNoListOfReports()
    {
        var app = Restored("App", ("net11.0", ["Alpha > Beta"]));

        var result = await Run("why", "Beta", app, "--json");

        Assert.AreSequenceEqual(["sourcePath", "target", "trace"], Data(result.Output, "why").EnumerateObject().Select(field => field.Name));
    }

    [TestMethod]
    [DataRow("why", "Beta")]
    [DataRow("check", "--forbid-package=Beta")]
    public async Task NoProjectRestored_IsAnErrorThatNamesThemAll(string command, string question)
    {
        Project("App");
        Project("Tool");

        var result = await Run(command, question, Root, "--json");

        Assert.AreEqual(2, result.Exit);
        var data = Data(result.Output, "error");
        Assert.AreEqual("restore-required", data.GetProperty("code").GetString());
        Assert.StartsWith($"Not restored: {Path.Combine("App", "App.csproj")}, {Path.Combine("Tool", "Tool.csproj")}", data.GetProperty("message").GetString());
        Assert.Contains("name a solution or project without it", data.GetProperty("message").GetString()!);
        Assert.IsFalse(data.TryGetProperty("candidates", out _));
    }

    [TestMethod]
    [DataRow("Broken.csproj", "<Project><Import Project=\"missing.props\" /></Project>", "missing.props", ArgumentsDisplayName = "A project MSBuild can't evaluate")]
    // On the MSBuild server a project sees no MSBUILDUSESERVER. Where the server can't be reached it sees 1, and a notice about
    // the server stood here in place of the reason (2027-01-01).
    [DataRow("Broken.csproj", "<Project><Import Project=\"server-$(MSBUILDUSESERVER)$(DOTNET_CLI_USE_MSBUILD_SERVER).props\" /></Project>", "server-00.props",
        ArgumentsDisplayName = "MSBuild evaluates it without its server")]
    [DataRow("project.assets.json", "{ \"version\": 3,", "LineNumber", ArgumentsDisplayName = "A restore that was cut off")]
    public async Task Why_AProjectThatCannotBeRead_IsNamedWithTheReason(string file, string text, string reason)
    {
        Restored("App", ("net11.0", ["Alpha > Beta"]));
        Restored("Broken", ("net11.0", ["Alpha"]));
        await File.WriteAllTextAsync(Path.Combine(Root, "Broken", file), text, context.CancellationToken);

        var result = await Run("why", "Beta", Root, "--plain");

        Assert.AreEqual(0, result.Exit, result.Error);
        Assert.Contains($"Not read: {Path.Combine("Broken", "Broken.csproj")} (", result.Output);
        Assert.Contains(reason, result.Output);
    }

    [TestMethod]
    public async Task Why_WithoutAFramework_ReadsEachOneAndARuntimeIdentifierThatAddsSomething()
    {
        var app = Restored("App", ("net8.0", ["Alpha > Beta"]), ("net8.0/osx-arm64", ["Alpha > Beta"]), ("net11.0", ["Alpha"]), ("net11.0/osx-arm64", ["Alpha > Beta"]), ("net11.0/win-x64", ["Alpha"]));

        var result = await Run("why", "Beta", app, "--plain");

        Assert.AreEqual(Lines("App (net8.0)", $"{app} -> Alpha/1.0.0 -> Beta/1.0.0", "App (net11.0/osx-arm64)", $"{app} -> Alpha/1.0.0 -> Beta/1.0.0", "Not in: App (net11.0)"),
            result.Output, result.Error);
        Assert.AreEqual(0, result.Exit);
    }

    [TestMethod]
    [DataRow("net11.0", "Beta", 0)]
    [DataRow("net11.0", "Gamma", 1)]
    [DataRow("net11.0/osx-arm64", "Beta", 0)]
    [DataRow("net11.0/osx-arm64", "Gamma", 1)]
    public async Task Why_AFrameworkThatIsNamed_MeansItsRuntimeIdentifiersToo(string target, string package, int exit)
    {
        var app = Restored("App", ("net8.0", ["Gamma"]), ("net11.0", ["Alpha"]), ("net11.0/osx-arm64", ["Alpha > Beta"]));

        var result = await Run("why", package, app, "--framework", target, "--plain");

        Assert.AreEqual(exit, result.Exit, result.Output + result.Error);
    }

    [TestMethod]
    [DataRow("Alpha > Beta", "Alpha", "net8.0", ArgumentsDisplayName = "The first framework has it")]
    [DataRow("Alpha", "Alpha > Beta", "net11.0", ArgumentsDisplayName = "The last framework has it")]
    [DataRow("Alpha > Beta", "Alpha > Beta", "net11.0, net8.0", ArgumentsDisplayName = "Both have it on the same path")]
    public async Task Check_WithoutAFramework_ListsAViolationOfAnyOfThemOnce(string net8, string net11, string frameworks)
    {
        var app = Restored("App", ("net8.0", [net8]), ("net11.0", [net11]));

        var result = await Run("check", app, "--forbid-package", "Beta", "--plain");

        Assert.AreEqual(Lines("FAIL: package Beta/1.0.0 matches 'Beta'.", $"  {app} -> Alpha/1.0.0 -> Beta/1.0.0 ({frameworks})"), result.Output, result.Error);
        Assert.AreEqual(1, result.Exit);
    }

    [TestMethod]
    [DataRow]
    [DataRow("--framework=net11.0")]
    public async Task Check_APackageThatOnlyARuntimeIdentifierBringsIn_IsForbiddenToo(params string[] options)
    {
        var app = Restored("App", ("net11.0", ["Alpha"]), ("net11.0/osx-arm64", ["Alpha > Beta"]));

        var result = await Run(["check", app, "--forbid-package", "Beta", .. options, "--plain"]);

        Assert.AreEqual(Lines("FAIL: package Beta/1.0.0 matches 'Beta'.", $"  {app} -> Alpha/1.0.0 -> Beta/1.0.0 (net11.0/osx-arm64)"), result.Output, result.Error);
        Assert.AreEqual(1, result.Exit);
    }

    [TestMethod]
    public async Task Check_APackageOfSeveralProjects_HasOneHeadingAboveTheirPaths()
    {
        var app = Restored("App", ("net11.0", ["Alpha > Beta"]));
        var lib = Restored("Lib", ("net11.0", ["Beta"]));

        var result = await Run("check", Root, "--forbid-package", "Beta", "--plain");

        Assert.AreEqual(Lines("FAIL: package Beta/1.0.0 matches 'Beta'.", $"  {app} -> Alpha/1.0.0 -> Beta/1.0.0 (net11.0)", $"  {lib} -> Beta/1.0.0 (net11.0)"),
            result.Output, result.Error);
    }

    // The restore writes ../App.Core/App.Core.csproj, as seen from the project that references it.
    [TestMethod]
    [DataRow("*/src/App.Core/*", 1, ArgumentsDisplayName = "By its folder")]
    [DataRow("<src>/App.Core/Orders.csproj", 1, ArgumentsDisplayName = "By its whole path")]
    [DataRow("src/App.Core/Orders.csproj", 1, "src/App.Core/Orders.csproj", ArgumentsDisplayName = "By its path in the repository")]
    [DataRow("Orders.csproj", 1, "Orders.csproj", ArgumentsDisplayName = "By its file")]
    [DataRow("orders", 1, "orders", ArgumentsDisplayName = "By the name of its file, which is not its package ID")]
    [DataRow("src*", 0, ArgumentsDisplayName = "Not by a folder that a rule without a slash begins with")]
    public async Task AProjectReference_IsFoundByItsPathAndByItsFileName(string rule, int exit, string name = "Orders")
    {
        var source = Directory.CreateDirectory(Path.Combine(Root, "src", "App")).Parent!.FullName;
        var assets = Path.Combine(source, "App", "project.assets.json");
        await File.WriteAllTextAsync(assets, Fixtures.Modify(restore =>
        {
            restore["project"] = new JsonObject { ["restore"] = new JsonObject { ["projectPath"] = Path.Combine(source, "App", "App.csproj") } };
            restore["libraries"]!["App.Core/1.0.0"]!["msbuildProject"] = "../App.Core/Orders.csproj";
        }), context.CancellationToken);

        var check = await Run("check", assets, "--forbid-project", rule.Replace("<src>", source, StringComparison.Ordinal), "--plain");
        var why = await Run("why", name, assets, "--plain");

        Assert.AreEqual(exit, check.Exit, check.Output + check.Error);
        Assert.EndsWith(" -> App.Core/1.0.0", why.Output.TrimEnd(), why.Error);
    }

    // ref prints ID/version, so that is what people paste.
    [TestMethod]
    public async Task Why_AnIdWithItsVersion_IsTheId()
    {
        var app = Restored("App", ("net11.0", ["Alpha > Beta"]));

        var result = await Run("why", "Beta/1.0.0", app, "--plain");

        Assert.AreEqual(Lines($"{app} -> Alpha/1.0.0 -> Beta/1.0.0"), result.Output, result.Error);
    }

    [TestMethod]
    [DataRow("packages")]
    [DataRow("assets")]
    public async Task OneFrameworkWithARuntimeTarget_NeedsNoChoice(string command)
    {
        var app = Restored("App", ("net11.0", ["Alpha"]), ("net11.0/osx-arm64", ["Alpha"]));

        var result = await Run(command, app, "--json");

        Assert.AreEqual(0, result.Exit, result.Output);
        Assert.AreEqual("net11.0", Data(result.Output, command).GetProperty("target").GetString());
    }

    [TestMethod]
    public async Task Check_FrameworkOfSeveralProjects_LeavesOutTheOnesThatAreNotForIt()
    {
        Restored("App", ("net11.0", ["Alpha"]));
        Restored("Lib", ("net8.0", ["Alpha > Beta"]));

        var result = await Run("check", Root, "--framework", "net11.0", "--forbid-package", "Beta", "--plain");

        Assert.AreEqual(Lines("PASS: none of 1 package in 1 project matches Beta."), result.Output, result.Error);
        Assert.AreEqual(0, result.Exit);
    }

    [TestMethod]
    public async Task Why_FrameworkThatNoProjectIsFor_IsAnErrorWithTheOnesThereAre()
    {
        Restored("App", ("net11.0", ["Alpha"]));
        Restored("Lib", ("net8.0", ["Alpha > Beta"]));

        var result = await Run("why", "Beta", Root, "--framework", "net9.0", "--json");

        Assert.AreEqual(2, result.Exit, result.Output);
        var data = Data(result.Output, "error");
        Assert.AreEqual("target-not-found", data.GetProperty("code").GetString());
        Assert.AreSequenceEqual(["net11.0", "net8.0"], data.GetProperty("candidates").EnumerateArray().Select(target => target.GetString()));
    }

    [TestMethod]
    [DataRow(new[] { "Alpha > Beta", "Gamma > Delta > Beta", "Omega", "Zeta > Alpha" }, "Gamma, Zeta", ArgumentsDisplayName = "Over other packages and over the one shown")]
    [DataRow(new[] { "Alpha > Beta", "Beta" }, "Alpha", ArgumentsDisplayName = "To a package that is direct itself")]
    public async Task Why_OtherDirectDependenciesThatLeadToIt_StandBelowTheTree(string[] chains, string others)
    {
        var app = Restored("App", ("net11.0", chains));

        var plain = await Run("why", "Beta", app, "--plain");
        var terminal = await Run("why", "Beta", app);

        Assert.EndsWith(Lines("Also through: " + others), plain.Output, plain.Error);
        Assert.Contains(Lines("Also through: " + others), terminal.Output);
    }

    [TestMethod]
    [DataRow(new[] { "why", "Swashbuckle" }, 1, ArgumentsDisplayName = "why")]
    [DataRow(new[] { "why", "Swashbuckle*" }, 1, ArgumentsDisplayName = "why with a wildcard, which it doesn't know")]
    [DataRow(new[] { "packages", "--package", "Swashbuckle" }, 0, ArgumentsDisplayName = "packages")]
    public async Task PartOfAName_NamesUpToFivePackagesThatContainIt(string[] question, int exit)
    {
        var app = Restored("App", ("net11.0",
            ["Swashbuckle.F", "Swashbuckle.E", "Swashbuckle.D", "Swashbuckle.C", "My.Swashbuckle", "Swashbuckle.A > Swashbuckle.B", "Other"]));

        var plain = await Run([.. question, app, "--plain"]);
        var terminal = await Run([.. question, app]);

        var answer = $"Nothing is called {question[^1]}. Similar: My.Swashbuckle, Swashbuckle.A, Swashbuckle.B, Swashbuckle.C, Swashbuckle.D and 2 more";
        Assert.AreEqual(answer, plain.Output.TrimEnd(), plain.Error);
        Assert.Contains(answer, terminal.Output);
        Assert.AreEqual(exit, plain.Exit);
    }

    [TestMethod]
    [DataRow(new[] { "why", "Absent" }, ArgumentsDisplayName = "No ID contains it")]
    [DataRow(new[] { "why", "project" }, ArgumentsDisplayName = "Only the root, which is no package, contains it")]
    [DataRow(new[] { "packages", "--package", "Alpha", "--direct" }, ArgumentsDisplayName = "It is there, but not directly")]
    public async Task ANameThatIsNoPartOfAnother_IsNotCalledUnknown(string[] question)
    {
        var app = Restored("App", ("net11.0", ["Gamma > Alpha"]));

        var result = await Run([.. question, app, "--plain"]);

        Assert.DoesNotContain("Similar", result.Output, result.Error);
    }

    [TestMethod]
    [DataRow("Newtonsoft.Json,Swashbuckle.AspNetCore")]
    [DataRow("Newtonsoft.Json;Swashbuckle.AspNetCore")]
    [DataRow("Newtonsoft.Json Swashbuckle.AspNetCore")]
    [DataRow("Newtonsoft.Json/13.0.3")]
    [DataRow("Newtonsoft.Json@13.0.3")]
    [DataRow("Newtonsoft.Json|Serilog")]
    [DataRow("--json", DisplayName = "an empty variable: --forbid-package $RULE --json")]
    [DataRow("--json", "--forbid-project", DisplayName = "an empty variable: --forbid-project $RULE --json")]
    public async Task Check_APatternThatCanMatchNothing_IsRefused(string pattern, string option = "--forbid-package")
    {
        var app = Restored("App", ("net11.0", ["Newtonsoft.Json"]));

        var result = await Run("check", app, option, pattern, "--json");

        Assert.AreEqual(2, result.Exit, result.Output);
        Assert.AreEqual($"'{pattern}' can match nothing. Write one pattern behind each {option}.",
            Data(result.Output, "error").GetProperty("message").GetString());
    }

    [TestMethod]
    public async Task Check_APass_SaysWhatItLookedAt()
    {
        Restored("App", ("net8.0", ["Alpha > Beta"]), ("net11.0", ["Alpha > Beta"]));
        Restored("Lib", ("net11.0", ["Alpha", "Gamma"]));

        var plain = await Run("check", Root, "--forbid-package", "Newtonsoft.Json", "--forbid-package", "Moq*", "--plain");
        var terminal = await Run("check", Root, "--forbid-package", "Newtonsoft.Json", "--forbid-package", "Moq*");

        Assert.AreEqual(Lines("PASS: none of 3 packages in 2 projects matches Newtonsoft.Json or Moq*."), plain.Output, plain.Error);
        Assert.Contains("PASS · none of 3 packages in 2 projects matches Newtonsoft.Json or Moq*", terminal.Output);
        Assert.AreEqual(0, plain.Exit);
    }

    [TestMethod]
    public async Task Check_APassOfProjectRules_CountsProjectReferences()
    {
        var assets = Path.Combine(Root, "project.assets.json");
        await File.WriteAllTextAsync(assets, Fixtures.Assets, context.CancellationToken);

        var result = await Run("check", assets, "--forbid-project", "*Other.csproj", "--plain");

        Assert.AreEqual(Lines("PASS: none of 1 restored project reference in 1 project matches *Other.csproj."), result.Output, result.Error);
    }

    [TestMethod]
    public async Task Check_SeveralProjects_ListsTheViolationsOfAllInOneReport()
    {
        var app = Restored("App", ("net11.0", ["Alpha > Beta"]));
        var lib = Restored("Lib", ("net8.0", ["Beta"]));
        Restored("Tool", ("net11.0", ["Alpha"]));

        var result = await Run("check", Root, "--forbid-package", "Beta", "--json");

        Assert.AreEqual(1, result.Exit, result.Output);
        var data = Data(result.Output, "check");
        Assert.AreEqual(Root, data.GetProperty("sourcePath").GetString());
        Assert.AreEqual("net11.0, net8.0", data.GetProperty("target").GetString());
        Assert.IsFalse(data.GetProperty("passed").GetBoolean());
        Assert.AreSequenceEqual([app, lib], data.GetProperty("violations").EnumerateArray()
            .Select(violation => violation.GetProperty("path")[0].GetProperty("projectPath").GetString()));
    }

    [TestMethod]
    public async Task Check_AProjectThatWasNeverRestored_IsNamedAndNoPass()
    {
        Restored("App", ("net11.0", ["Alpha"]));
        Project("Tool");

        var result = await Run("check", Root, "--forbid-package", "Beta", "--plain");

        Assert.AreEqual(2, result.Exit, result.Output);
        Assert.Contains("error [restore-required]: Not restored: " + Path.Combine("Tool", "Tool.csproj"), result.Error);
    }

    [TestMethod]
    public async Task Check_AProjectWithAnUncertainGraph_IsNamed()
    {
        Restored("App", ("net11.0", ["Alpha"]));
        var lib = Project("Lib");
        await File.WriteAllTextAsync(Path.Combine(Root, "Lib", "project.assets.json"), Fixtures.Modify(restore =>
        {
            restore["project"] = new JsonObject { ["restore"] = new JsonObject { ["projectPath"] = lib } };
            restore["projectFileDependencyGroups"]!["net10.0"]!.AsArray().Add("Pruned >= 1.0.0");
        }), context.CancellationToken);

        var result = await Run("check", Root, "--forbid-package", "Beta", "--json");

        Assert.AreEqual(2, result.Exit, result.Output);
        var data = Data(result.Output, "error");
        Assert.AreEqual("inconclusive-policy", data.GetProperty("code").GetString());
        Assert.AreEqual(lib, data.GetProperty("input").GetString());
    }

    [TestMethod]
    [DataRow(new[] { "why", "Alpha" }, ArgumentsDisplayName = "why")]
    [DataRow(new[] { "packages" }, ArgumentsDisplayName = "packages")]
    [DataRow(new[] { "assets" }, ArgumentsDisplayName = "assets")]
    [DataRow(new[] { "check", "--forbid-package", "Beta" }, ArgumentsDisplayName = "check")]
    public async Task AClassicSolution_IsReadLikeASlnx(string[] question)
    {
        Restored("App", ("net11.0", ["Alpha"]));
        Project("Unlisted");
        var solution = Path.Combine(Root, "Classic.sln");
        await File.WriteAllTextAsync(solution, """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "src", "src", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "App", "App\App.csproj", "{22222222-2222-2222-2222-222222222222}"
            EndProject
            """, context.CancellationToken);

        var result = await Run([.. question, solution, "--json"]);

        Assert.AreEqual(0, result.Exit, result.Output);
    }

    [TestMethod]
    [DataRow("packages")]
    [DataRow("why", "Alpha")]
    [DataRow("unused")]
    public async Task AProjectWithPackagesConfig_IsNotSentToDotnetRestore(params string[] question)
    {
        var project = Project("Old");
        await File.WriteAllTextAsync(Path.Combine(Root, "Old", "packages.config"), "<packages/>", context.CancellationToken);

        var result = await Run([.. question, project, "--json"]);

        Assert.AreEqual(2, result.Exit);
        var data = Data(result.Output, "error");
        Assert.AreEqual("unsupported-project", data.GetProperty("code").GetString());
        Assert.AreEqual("Old.csproj uses packages.config, which ref does not read.", data.GetProperty("message").GetString());
    }

    [TestMethod]
    public async Task APackagesConfigThatWasLeftBeside_IsNoReasonNotToRestore()
    {
        var project = Path.Combine(Root, "New.csproj");
        await File.WriteAllTextAsync(project, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(Root, "packages.config"), "<packages/>", context.CancellationToken);

        var result = await Run("packages", project, "--json");

        Assert.AreEqual("restore-required", Data(result.Output, "error").GetProperty("code").GetString());
    }

    [TestMethod]
    [DataRow("why", "Alpha")]
    [DataRow("packages")]
    [DataRow("check", "--forbid-package=Beta")]
    public async Task AFolderWithOneSolution_MeansTheProjectsItLists(params string[] question)
    {
        Restored("App", ("net11.0", ["Alpha"]));
        Project("Unlisted");
        Solution("App");

        var result = await Run([.. question, Root, "--plain"]);

        Assert.AreEqual(0, result.Exit, result.Error);
        Assert.DoesNotContain("Unlisted", result.Output);
    }

    // A project that the solution doesn't list was not read, so an answer that says no names the solution.
    [TestMethod]
    [DataRow(new[] { "App" }, "in 1 project of Repository.slnx")]
    [DataRow(new[] { "App", "Lib" }, "in 2 projects of Repository.slnx")]
    public async Task ANo_NamesTheSolutionItIsAbout(string[] listed, string expected)
    {
        Restored("App", ("net11.0", ["Alpha"]));
        Restored("Lib", ("net11.0", ["Alpha"]));
        Restored("Unlisted", ("net11.0", ["Beta"]));
        var solution = Solution(listed);

        var why = await Run("why", "Beta", Root, "--plain");
        var check = await Run("check", Root, "--forbid-package", "Beta", "--plain");
        var json = await Run("check", Root, "--forbid-package", "Beta", "--json");

        Assert.AreEqual(Lines($"No dependency path to 'Beta' {expected}."), why.Output, why.Error);
        Assert.AreEqual(Lines($"PASS: none of 1 package {expected} matches Beta."), check.Output, check.Error);
        Assert.AreEqual(solution, Data(json.Output, "check").GetProperty("sourcePath").GetString());
    }

    [TestMethod]
    public async Task Why_APackageThatNoProjectHas_IsOneLine()
    {
        Restored("App", ("net8.0", ["Alpha"]), ("net11.0", ["Alpha"]));
        Restored("Lib", ("net11.0", ["Alpha"]));

        var result = await Run("why", "Absent", Root, "--plain");

        Assert.AreEqual(Lines("No dependency path to 'Absent' in 2 projects."), result.Output, result.Error);
    }

    [TestMethod]
    [DataRow("packages", "Serilog", "file-not-found")]
    [DataRow("assets", "Missing.csproj", "path-not-found")]
    [DataRow("check", "Missing.slnx", "path-not-found")]
    public async Task APathThatDoesNotExist_SaysHowToAskForAPackage(string command, string path, string code)
    {
        var result = await Run(command, Path.Combine(Root, path), "--json");

        Assert.AreEqual(2, result.Exit);
        var data = Data(result.Output, "error");
        Assert.AreEqual(code, data.GetProperty("code").GetString());
        Assert.AreEqual("No project, folder or assets file has this path. To ask for a package: ref why <package> [<project>].",
            data.GetProperty("message").GetString());
    }

    [TestMethod]
    [DataRow("why", "ref why <dependency> [<project>]")]
    [DataRow("packages", "ref packages [<project>]")]
    [DataRow("assets", "ref assets [<project>]")]
    [DataRow("check", "ref check [<project>]")]
    public async Task Help_CallsTheInputAProject(string command, string usage)
    {
        var result = await Run("help", command);

        Assert.Contains(usage, result.Output);
        Assert.Contains(".slnx or .sln", result.Output);
    }

    [TestMethod]
    [DataRow("packages")]
    [DataRow("assets")]
    public async Task SeveralProjects_AreAChoiceWithoutAWayToAnotherQuestion(string command)
    {
        Project("App");
        Project("Lib");

        var result = await Run(command, Root, "--json");

        Assert.AreEqual(2, result.Exit);
        var data = Data(result.Output, "error");
        Assert.AreEqual("ambiguous-project", data.GetProperty("code").GetString());
        Assert.DoesNotContain("ref review", data.GetProperty("message").GetString()!);
    }
}
