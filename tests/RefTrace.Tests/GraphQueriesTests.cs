using Fprog;
using RefTrace.Core;

namespace RefTrace.Tests;

[TestClass]
public sealed class GraphQueriesTests
{
    private static PolicyReport CheckOk(
        DependencyGraph graph,
        string[] forbiddenPackages,
        string[] forbiddenProjects,
        bool ignoreProjectPathCase = false) =>
        GraphQueries.Check(graph, [.. forbiddenPackages], [.. forbiddenProjects], ignoreProjectPathCase) switch
        {
            Ok<PolicyReport> ok => ok.Value,
            Error<PolicyFailure> failure => throw new AssertFailedException($"{failure.Reason.Code}: {failure.Reason.Message}"),
        };

    private static PolicyFailure CheckError(
        DependencyGraph graph,
        string[] forbiddenPackages,
        string[] forbiddenProjects,
        bool ignoreProjectPathCase = false) =>
        GraphQueries.Check(graph, [.. forbiddenPackages], [.. forbiddenProjects], ignoreProjectPathCase) switch
        {
            Error<PolicyFailure> failure => failure.Reason,
            Ok<PolicyReport> => throw new AssertFailedException("Expected PolicyFailure, got Ok."),
        };

    [TestMethod]
    public void Explain_TransitiveDependency_ReturnsCompleteCaseInsensitivePath()
    {
        var trace = GraphQueries.Explain(Fixtures.Read(), "bEtA");
        Assert.IsTrue(trace.Found);
        CollectionAssert.AreEqual(new[] { "$project", "App.Core", "Alpha", "Beta" }, trace.Path.Select(n => n.Id).ToArray());
    }

    [TestMethod]
    public void Explain_CycleAndShorterRoute_TerminatesWithShortestPath()
    {
        var baseGraph = Fixtures.Read();
        var graph = new DependencyGraph(
            baseGraph.SourcePath, baseGraph.ProjectPath, baseGraph.Target, baseGraph.Framework, baseGraph.RuntimeIdentifier,
            baseGraph.RootId, baseGraph.Nodes,
            [.. baseGraph.Edges, new DependencyEdge("Beta", "Alpha", "2.0.0"), new DependencyEdge(baseGraph.RootId, "Beta", "3.0.0")],
            baseGraph.UnresolvedDeclarations) { AnalyzerAssetsRecorded = baseGraph.AnalyzerAssetsRecorded };
        var trace = GraphQueries.Explain(graph, "Beta");
        string[] expected = ["$project", "Beta"];
        CollectionAssert.AreEqual(expected, trace.Path.Select(n => n.Id).ToArray());
    }

    [TestMethod]
    public void Explain_AbsentDependency_ReturnsNotFoundAndEmptyPath()
    {
        var trace = GraphQueries.Explain(Fixtures.Read(), "Missing");
        Assert.IsFalse(trace.Found);
        Assert.IsEmpty(trace.Path);
    }

    [TestMethod]
    public void Check_ForbiddenTransitivePackage_ReturnsViolationAndEvidencePath()
    {
        var report = CheckOk(Fixtures.Read(), ["be*"], []);
        Assert.IsFalse(report.Passed);
        Assert.HasCount(1, report.Violations);
        Assert.AreEqual("Beta", report.Violations[0].Dependency.Id);
        Assert.HasCount(4, report.Violations[0].Path);
    }

    [TestMethod]
    public void Check_OverlappingRulesKeepEachMatchAndItsDeterministicShortestPath()
    {
        var baseGraph = Fixtures.Read();
        var root = baseGraph.Nodes.Single(n => n.Id == baseGraph.RootId);
        var alpha = baseGraph.Nodes.Single(n => n.Id == "Alpha");
        var beta = baseGraph.Nodes.Single(n => n.Id == "Beta");
        var isolated = new DependencyNode("Isolated", alpha.Version, alpha.Kind, alpha.ProjectPath, alpha.CompileAssets, alpha.RuntimeAssets, alpha.AnalyzerAssets);
        var zeta = new DependencyNode("Zeta", alpha.Version, alpha.Kind, alpha.ProjectPath, alpha.CompileAssets, alpha.RuntimeAssets, alpha.AnalyzerAssets);
        var graph = new DependencyGraph(
            baseGraph.SourcePath, baseGraph.ProjectPath, baseGraph.Target, baseGraph.Framework, baseGraph.RuntimeIdentifier,
            baseGraph.RootId,
            [root, alpha, beta, isolated, zeta],
            [new(root.Id, "Zeta", ""), new(root.Id, "Alpha", ""), new("Zeta", "Beta", ""),
                new("ALPHA", "beta", ""), new("Beta", "Alpha", "")],
            baseGraph.UnresolvedDeclarations) { AnalyzerAssetsRecorded = baseGraph.AnalyzerAssetsRecorded };

        var report = CheckOk(graph, ["*", "b*"], []);

        Assert.AreSequenceEqual(
            [("Alpha", "*", "$project/Alpha"), ("Beta", "*", "$project/Alpha/Beta"),
                ("Beta", "b*", "$project/Alpha/Beta"), ("Isolated", "*", ""), ("Zeta", "*", "$project/Zeta")],
            report.Violations.Select(v => (v.Dependency.Id, v.Pattern, string.Join('/', v.Path.Select(n => n.Id)))));
    }

    [TestMethod]
    public void Check_ForbiddenProjectPath_MatchesRecordedProject()
    {
        var report = CheckOk(Fixtures.Read(), [], ["*/App.Core.csproj"]);
        Assert.IsFalse(report.Passed);
        Assert.AreEqual("App.Core", report.Violations.Single().Dependency.Id);
    }

    [TestMethod]
    public void Check_ProjectPathCaseSensitivityFollowsExplicitFlag()
    {
        var graph = Fixtures.Read();
        var caseInsensitive = CheckOk(graph, [], ["*/app.core.csproj"], ignoreProjectPathCase: true);
        var caseSensitive = CheckOk(graph, [], ["*/app.core.csproj"], ignoreProjectPathCase: false);
        Assert.IsFalse(caseInsensitive.Passed);
        Assert.AreEqual("App.Core", caseInsensitive.Violations.Single().Dependency.Id);
        Assert.IsTrue(caseSensitive.Passed);
    }

    [TestMethod]
    public void Check_AllowedGraph_PassesWithoutViolations()
    {
        var report = CheckOk(Fixtures.Read(), ["Other.*"], ["*.Tests.csproj"]);
        Assert.IsTrue(report.Passed);
        Assert.IsEmpty(report.Violations);
    }

    [TestMethod]
    public void Check_MissingRulesOrUncertainDirectDependencies_RefusesSuccess()
    {
        Assert.AreEqual("invalid-argument", CheckError(Fixtures.Read(), [], []).Code);
        var baseGraph = Fixtures.Read();
        var graph = new DependencyGraph(
            baseGraph.SourcePath, baseGraph.ProjectPath, baseGraph.Target, baseGraph.Framework, baseGraph.RuntimeIdentifier,
            baseGraph.RootId, baseGraph.Nodes, baseGraph.Edges, ["Pruned >= 1.0.0"]) { AnalyzerAssetsRecorded = baseGraph.AnalyzerAssetsRecorded };
        Assert.AreEqual("inconclusive-policy", CheckError(graph, ["Pruned"], []).Code);
    }

    [TestMethod]
    public void Check_UnresolvedMatchingConstraint_RefusesSuccess()
    {
        var json = Fixtures.Modify(j => j["targets"]!["net10.0"]!.AsObject().Remove("Beta/3.0.0"));
        var graph = Fixtures.Read(json);
        Assert.AreEqual("inconclusive-policy", CheckError(graph, ["Beta"], []).Code);
        var unrelated = CheckOk(graph, ["Other.*"], []);
        CollectionAssert.AreEqual(new[] { "Beta" }, unrelated.UnresolvedDependencies.ToArray());
    }
}
