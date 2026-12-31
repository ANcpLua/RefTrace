using System.Text.Json.Nodes;
using Ward;
using RefTrace.Core;

namespace RefTrace.Tests;

[TestClass]
public sealed class AssetsInspectorTests
{
    [TestMethod]
    public void Read_PreservesResolvedVersionsAssetsAndProjectReference()
    {
        var graph = Fixtures.Read();
        Assert.AreEqual("net10.0", graph.Framework);
        Assert.AreEqual("/fixture/project.assets.json", graph.SourcePath);
        Assert.HasCount(4, graph.Nodes);
        Assert.HasCount(3, graph.Edges);
        var project = graph.Nodes.Single(n => n.Id == "App.Core");
        Assert.AreEqual("project", project.Kind);
        Assert.AreEqual(Path.GetFullPath("../App.Core/App.Core.csproj", Path.GetDirectoryName(Path.GetFullPath(graph.ProjectPath))!), project.ProjectPath);
        var alpha = graph.Nodes.Single(n => n.Id == "Alpha");
        Assert.AreEqual("2.0.0", alpha.Version);
        CollectionAssert.AreEqual(new[] { "ref/net10.0/Alpha.dll" }, alpha.CompileAssets.ToArray());
        CollectionAssert.AreEqual(new[] { "lib/net10.0/Alpha.dll" }, alpha.RuntimeAssets.ToArray());
        Assert.IsEmpty(graph.UnresolvedDeclarations);
    }

    [TestMethod]
    public void Read_WithoutAnalyzerOptIn_LeavesAnalyzerAssetsUnrecorded()
    {
        var graph = Fixtures.Read();
        Assert.IsFalse(graph.AnalyzerAssetsRecorded);
        Assert.IsTrue(graph.Nodes.All(n => n.AnalyzerAssets is null));
    }

    [TestMethod]
    public void Read_AnalyzerOptIn_RecordsAnalyzerAssetsPerPackage()
    {
        var graph = Fixtures.Read(Fixtures.WithAnalyzerAssets());
        Assert.IsTrue(graph.AnalyzerAssetsRecorded);
        var alpha = graph.Nodes.Single(n => n.Id == "Alpha");
        CollectionAssert.AreEqual(new[]
        {
            "analyzers/dotnet/roslyn4.8/cs/Alpha.Analyzers.dll", "analyzers/dotnet/roslyn5.0/cs/Alpha.Analyzers.dll"
        }, alpha.AnalyzerAssets!.Value.ToArray());
        CollectionAssert.AreEqual(new[] { "ref/net10.0/Alpha.dll" }, alpha.CompileAssets.ToArray());
        Assert.IsEmpty(graph.Nodes.Single(n => n.Id == "Beta").AnalyzerAssets!.Value);
    }

    [TestMethod]
    public void Read_RestoredAnalyzerFixture_ListsTheGlobalAnalyzerPackage()
    {
        // tests/RefTrace.AnalyzerAssetsFixture sets RestoreEnableAnalyzerAssets; the solution build restores it.
        var assets = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
            "obj", "RefTrace.AnalyzerAssetsFixture", "project.assets.json"));
        var graph = AssetsInspector.Read(assets);
        Assert.IsTrue(graph.AnalyzerAssetsRecorded);
        var analyzer = graph.Nodes.Single(n => n.Id == "Meziantou.Analyzer");
        Assert.IsEmpty(analyzer.CompileAssets);
        Assert.IsEmpty(analyzer.RuntimeAssets);
        Assert.IsTrue(analyzer.AnalyzerAssets!.Value.Any(path => path.StartsWith("analyzers/dotnet/", StringComparison.Ordinal)
            && path.EndsWith("/cs/Meziantou.Analyzer.dll", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Read_RuntimeTarget_IsReadOnlyWhenItIsNamed()
    {
        var json = Fixtures.Modify(j => j["targets"]!["net10.0/linux-x64"] = j["targets"]!["net10.0"]!.DeepClone());
        Assert.IsNull(Fixtures.Read(json).RuntimeIdentifier);
        var graph = Fixtures.Read(json, "net10.0/linux-x64");
        Assert.AreEqual("linux-x64", graph.RuntimeIdentifier);
        Assert.AreEqual("net10.0", graph.Framework);
    }

    [TestMethod]
    public void Read_VersionFourAndAlias_SelectsMatchingDependencyGroup()
    {
        var json = Fixtures.Modify(j =>
        {
            j["version"] = 4;
            j["targets"] = new JsonObject { ["modern"] = j["targets"]!["net10.0"]!.DeepClone() };
            j["projectFileDependencyGroups"] = new JsonObject { ["modern"] = new JsonArray("App.Core >= 1.0.0") };
            j["project"] = JsonNode.Parse("""
                { "version": "1.0.0", "restore": { "projectUniqueName": "/app/App.csproj", "projectPath": "/app/App.csproj", "projectName": "App", "originalTargetFrameworks": ["modern"], "frameworks": { "modern": { "targetAlias": "modern" } } }, "frameworks": { "modern": { "framework": "net10.0", "targetAlias": "modern", "dependencies": { "App.Core": { "target": "Project", "version": "[1.0.0, )" } } } } }
                """);
        });
        var graph = Fixtures.Read(json, "modern");
        Assert.AreEqual("net10.0", graph.Framework);
        Assert.AreEqual("/app/App.csproj", graph.ProjectPath);
        Assert.AreEqual("App.Core", graph.Edges.Single(e => e.From == graph.RootId).To);
    }

    [TestMethod]
    [DataRow("not json")]
    [DataRow("{}")]
    [DataRow("{\"version\":99,\"targets\":{\"net10.0\":{}}}")]
    public void Read_InvalidOrUnsupportedArtifacts_AreRejected(string json)
        => Assert.ThrowsExactly<InspectionException>(() => Fixtures.Read(json));

    [TestMethod]
    public void Read_OmittedTransitiveLibrary_IsExplicitlyUnresolved()
    {
        var json = Fixtures.Modify(j => j["targets"]!["net10.0"]!.AsObject().Remove("Beta/3.0.0"));
        var graph = Fixtures.Read(json);
        Assert.AreEqual("unresolved", graph.Nodes.Single(n => n.Id == "Beta").Kind);
        Assert.AreEqual("Alpha", graph.Edges.Single(e => e.To == "Beta").From);
    }

    [TestMethod]
    public void Read_OmittedDirectLibrary_PreservesUncertainty()
    {
        var json = Fixtures.Modify(j => j["projectFileDependencyGroups"]!["net10.0"]!.AsArray().Add("Pruned >= 1.0.0"));
        var graph = Fixtures.Read(json);
        CollectionAssert.AreEqual(new[] { "Pruned >= 1.0.0" }, graph.UnresolvedDeclarations.ToArray());
    }

    [TestMethod]
    public void Read_FailedRestore_IsRejected()
    {
        var json = Fixtures.Modify(j => j["logs"] = JsonNode.Parse("""[{"code":"NU1101","level":"Error","message":"Missing dependency"}]"""));
        Assert.ThrowsExactly<InspectionException>(() => Fixtures.Read(json));
    }

    [TestMethod]
    public void Read_UnknownTarget_IsRejected()
        => Assert.ThrowsExactly<InspectionException>(() => Fixtures.Read(target: "net9.0"));

    [TestMethod]
    public void Read_MissingDirectDependencyGroup_IsRejected()
    {
        var json = Fixtures.Modify(j => j["projectFileDependencyGroups"] = new JsonObject());
        Assert.ThrowsExactly<InspectionException>(() => Fixtures.Read(json));
    }

    [TestMethod]
    public void Read_EmptyResolvedTarget_IsAValidEmptyGraph()
    {
        var json = """{"version":3,"targets":{"net10.0":{}},"libraries":{},"projectFileDependencyGroups":{"net10.0":[]}}""";
        var graph = Fixtures.Read(json);
        Assert.HasCount(1, graph.Nodes);
        Assert.IsEmpty(graph.Edges);
        var check = GraphQueries.Check(graph, ["Anything"], [], ignoreProjectPathCase: false);
        Assert.IsTrue(check is Ok<PolicyReport> { Value.Passed: true });
    }

    [TestMethod]
    public void Read_DuplicateCaseLibraries_DoesNotThrowArgumentException()
    {
        const string json = """
            {
              "version": 3,
              "targets": { "net10.0": { "Foo/1.0.0": { "type": "package" } } },
              "libraries": {
                "Foo/1.0.0": { "type": "package", "path": "foo/1.0.0", "files": [] },
                "foo/1.0.0": { "type": "package", "path": "foo/1.0.0", "files": [] }
              },
              "projectFileDependencyGroups": { "net10.0": ["Foo >= 1.0.0"] }
            }
            """;
        var graph = Fixtures.Read(json);
        Assert.HasCount(2, graph.Nodes);
    }

    [TestMethod]
    public void Read_DuplicatePackageVersionsInTarget_RejectsAsInvalidArtifact()
    {
        const string json = """
            {
              "version": 3,
              "targets": {
                "net10.0": {
                  "Alpha/1.0.0": { "type": "package" },
                  "Alpha/2.0.0": { "type": "package" }
                }
              },
              "libraries": {
                "Alpha/1.0.0": { "type": "package", "path": "alpha/1.0.0", "files": [] },
                "Alpha/2.0.0": { "type": "package", "path": "alpha/2.0.0", "files": [] }
              },
              "projectFileDependencyGroups": { "net10.0": ["Alpha >= 1.0.0"] }
            }
            """;
        var error = Assert.ThrowsExactly<InspectionException>(() => Fixtures.Read(json));
        Assert.AreEqual("invalid-artifact", error.Code);
        StringAssert.Contains(error.Message, "Alpha");
    }
}
