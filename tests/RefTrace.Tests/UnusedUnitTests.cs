using System.Text;
using RefTrace.Build;
using RefTrace.Cli;
using RefTrace.Core;
using RefTrace.Metadata;

namespace RefTrace.Tests;

[TestClass]
public sealed class UnusedUnitTests(TestContext context)
{
    private static readonly IReadOnlyList<ConditionalAttributeType> JetBrainsLike =
    [
        new("JetBrains.Annotations", "JetBrains.Annotations.PublicAPIAttribute", "PublicAPIAttribute", "PublicAPI", ["JETBRAINS_ANNOTATIONS"]),
        new("JetBrains.Annotations", "JetBrains.Annotations.NotNullAttribute", "NotNullAttribute", "NotNull", ["JETBRAINS_ANNOTATIONS"]),
        new("JetBrains.Annotations", "JetBrains.Annotations.UsedImplicitlyAttribute", "UsedImplicitlyAttribute", "UsedImplicitly", ["JETBRAINS_ANNOTATIONS"])
    ];

    private static ConditionalAttributeScanner.SourceFile Source(string path, string code)
        => new(path, new CSharpText(code));

    [TestMethod]
    public void ConditionalScanner_MatchesImportedAttributeAndReturnsLocation()
    {
        var file = Source("FixtureProject.cs", """
            using System;
            using JetBrains.Annotations;

            namespace Sample;

            [PublicAPI]
            public sealed class FixtureProject
            {
            }
            """);

        var match = ConditionalAttributeScanner.FindFirstMatch([file], [], new Dictionary<string, string>(StringComparer.Ordinal), JetBrainsLike);
        Assert.IsNotNull(match);
        Assert.AreEqual("FixtureProject.cs", match.File);
        Assert.AreEqual(6, match.Line);
        Assert.AreEqual("PublicAPI", match.AttributeName);
    }

    [TestMethod]
    public void ConditionalScanner_MatchesGlobalUsingAliasAndQualifiedSyntax()
    {
        var globalUsings = Source("GlobalUsings.cs", "global using JetBrains.Annotations;");
        var consumer = Source("Consumer.cs", """
            namespace Sample;
            public class C
            {
                public void M([NotNull] string x) { }
            }
            """);
        var globalMatch = ConditionalAttributeScanner.FindFirstMatch([globalUsings, consumer], [], new Dictionary<string, string>(StringComparer.Ordinal), JetBrainsLike);
        Assert.IsNotNull(globalMatch);
        Assert.AreEqual("Consumer.cs", globalMatch.File);
        Assert.AreEqual("NotNull", globalMatch.AttributeName);

        var qualified = Source("Qualified.cs", """
            namespace Sample;
            [global::JetBrains.Annotations.UsedImplicitly("reflection")]
            public class Q { }
            """);
        var qualifiedMatch = ConditionalAttributeScanner.FindFirstMatch([qualified], [], new Dictionary<string, string>(StringComparer.Ordinal), JetBrainsLike);
        Assert.IsNotNull(qualifiedMatch);
        Assert.AreEqual("UsedImplicitly", qualifiedMatch.AttributeName);

        var aliased = Source("Aliased.cs", """
            using JB = JetBrains.Annotations;
            namespace Sample;
            [JB.PublicAPI]
            public class A { }
            """);
        var aliasMatch = ConditionalAttributeScanner.FindFirstMatch([aliased], [], new Dictionary<string, string>(StringComparer.Ordinal), JetBrainsLike);
        Assert.IsNotNull(aliasMatch);
        Assert.AreEqual("PublicAPI", aliasMatch.AttributeName);

        var msbuildUsing = Source("MsBuildUsing.cs", "[PublicAPI]\npublic class M { }");
        var msbuildMatch = ConditionalAttributeScanner.FindFirstMatch([msbuildUsing], ["JetBrains.Annotations"], new Dictionary<string, string>(StringComparer.Ordinal), JetBrainsLike);
        Assert.IsNotNull(msbuildMatch);
        Assert.AreEqual("PublicAPI", msbuildMatch.AttributeName);
    }

    [TestMethod]
    public void ConditionalScanner_MatchesGlobalPrefixedUsingDirectivesAndAliases()
    {
        var localGlobalPrefix = Source("LocalGlobalPrefix.cs", """
            using global::JetBrains.Annotations;
            namespace Sample;
            [PublicAPI]
            public sealed class L { }
            """);
        var localMatch = ConditionalAttributeScanner.FindFirstMatch([localGlobalPrefix], [], new Dictionary<string, string>(StringComparer.Ordinal), JetBrainsLike);
        Assert.IsNotNull(localMatch);
        Assert.AreEqual("PublicAPI", localMatch.AttributeName);

        var globalUsingPrefix = Source("GlobalUsings.cs", "global using global::JetBrains.Annotations;");
        var consumer = Source("Consumer.cs", """
            namespace Sample;
            public sealed class C { public void M([NotNull] string x) { } }
            """);
        var globalMatch = ConditionalAttributeScanner.FindFirstMatch([globalUsingPrefix, consumer], [], new Dictionary<string, string>(StringComparer.Ordinal), JetBrainsLike);
        Assert.IsNotNull(globalMatch);
        Assert.AreEqual("NotNull", globalMatch.AttributeName);

        var aliasedNs = Source("AliasedNs.cs", """
            using JB = global::JetBrains.Annotations;
            namespace Sample;
            [JB.PublicAPI]
            public sealed class A { }
            """);
        var aliasNsMatch = ConditionalAttributeScanner.FindFirstMatch([aliasedNs], [], new Dictionary<string, string>(StringComparer.Ordinal), JetBrainsLike);
        Assert.IsNotNull(aliasNsMatch);
        Assert.AreEqual("PublicAPI", aliasNsMatch.AttributeName);

        var aliasedAttr = Source("AliasedAttr.cs", """
            using Pub = global::JetBrains.Annotations.PublicAPIAttribute;
            namespace Sample;
            [Pub]
            public sealed class P { }
            """);
        var aliasAttrMatch = ConditionalAttributeScanner.FindFirstMatch([aliasedAttr], [], new Dictionary<string, string>(StringComparer.Ordinal), JetBrainsLike);
        Assert.IsNotNull(aliasAttrMatch);
        Assert.AreEqual("PublicAPI", aliasAttrMatch.AttributeName);

        var msbuildPrefixed = Source("MsBuildPrefixed.cs", "[PublicAPI]\npublic sealed class M { }");
        var msbuildMatch = ConditionalAttributeScanner.FindFirstMatch([msbuildPrefixed], ["global::JetBrains.Annotations"], new Dictionary<string, string>(StringComparer.Ordinal), JetBrainsLike);
        Assert.IsNotNull(msbuildMatch);
        Assert.AreEqual("PublicAPI", msbuildMatch.AttributeName);
    }

    [TestMethod]
    public void ConditionalScanner_IgnoresCommentsStringsUnrelatedNamespacesUnusedUsingsAndIndexers()
    {
        var files = new[]
        {
            // Comment and string literal mentioning [PublicAPI]
            Source("CommentsAndStrings.cs", """
                using JetBrains.Annotations;
                namespace Sample;
                public class C
                {
                    // [PublicAPI]
                    /* [UsedImplicitly] */
                    public const string S = "[PublicAPI]";
                }
                """),
            // Same short name [NotNull] from System.Diagnostics.CodeAnalysis without JetBrains.Annotations import
            Source("DifferentNamespace.cs", """
                using System.Diagnostics.CodeAnalysis;
                namespace Sample;
                public class D
                {
                    public static void Guard([NotNull] object? x) { }
                }
                """),
            // Indexer expression and collection expression using an identifier named PublicAPI
            Source("Expressions.cs", """
                using JetBrains.Annotations;
                namespace Sample;
                public class E
                {
                    public int Run(int[] arr, int PublicAPI)
                    {
                        int[] xs = [PublicAPI];
                        return arr[PublicAPI] + xs[0];
                    }
                }
                """)
        };

        var match = ConditionalAttributeScanner.FindFirstMatch(files, [], new Dictionary<string, string>(StringComparer.Ordinal), JetBrainsLike);
        Assert.IsNull(match);
    }

    [TestMethod]
    public void ConditionalScanner_MatchesGenericAttributesQualifiedAliasedAndImportedWithConditions()
    {
        IReadOnlyList<ConditionalAttributeType> genericAttrs =
        [
            new("My.Annotations", "My.Annotations.GenericMarkerAttribute`1", "GenericMarkerAttribute", "GenericMarker", ["MY_MARKERS"])
        ];

        var qualified = Source("Qualified.cs", """
            namespace Sample;
            [My.Annotations.GenericMarker<int>]
            public sealed class Q { }
            """);
        var qMatch = ConditionalAttributeScanner.FindFirstMatch([qualified], [], new Dictionary<string, string>(StringComparer.Ordinal), genericAttrs);
        Assert.IsNotNull(qMatch);
        Assert.AreEqual("GenericMarker", qMatch.AttributeName);
        CollectionAssert.AreEqual(new[] { "MY_MARKERS" }, qMatch.Conditions.ToArray());

        var aliased = Source("Aliased.cs", """
            using MA = My.Annotations;
            namespace Sample;
            [MA.GenericMarker<string>]
            public sealed class A { }
            """);
        var aMatch = ConditionalAttributeScanner.FindFirstMatch([aliased], [], new Dictionary<string, string>(StringComparer.Ordinal), genericAttrs);
        Assert.IsNotNull(aMatch);
        Assert.AreEqual("GenericMarker", aMatch.AttributeName);
        CollectionAssert.AreEqual(new[] { "MY_MARKERS" }, aMatch.Conditions.ToArray());
    }

    [TestMethod]
    public void ReadTargetAssets_SelectsRidTargetInSingleParse()
    {
        const string assetsJson = """
            {
              "version": 3,
              "targets": {
                "net11.0": {},
                "net11.0/osx-arm64": {}
              },
              "libraries": {},
              "packageFolders": { "/tmp/packages/": {} },
              "projectFileDependencyGroups": { "net11.0": [] }
            }
            """;

        using var ridStream = new MemoryStream(Encoding.UTF8.GetBytes(assetsJson));
        var withRid = AssetsInspector.ReadTargetAssets(ridStream, "/fixture/project.assets.json", "net11.0", "osx-arm64");
        Assert.AreEqual("net11.0", withRid.Graph.Framework);
        Assert.AreEqual("osx-arm64", withRid.Graph.RuntimeIdentifier);

        using var neutralStream = new MemoryStream(Encoding.UTF8.GetBytes(assetsJson));
        var neutral = AssetsInspector.ReadTargetAssets(neutralStream, "/fixture/project.assets.json", "net11.0");
        Assert.AreEqual("net11.0", neutral.Graph.Framework);
        Assert.IsNull(neutral.Graph.RuntimeIdentifier);
    }

    [TestMethod]
    public void ReadTargetAssets_FiltersNuGetPlaceholdersAndReadsPackageAnalyzerFiles()
    {
        const string assetsJson = """
            {
              "version": 3,
              "targets": {
                "net11.0": {
                  "Placeholder.Lib/1.0.0": {
                    "type": "package",
                    "compile": { "lib/net11.0/Placeholder.Lib.dll": {} },
                    "runtime": { "lib/net11.0/Placeholder.Lib.dll": {} },
                    "analyzers": { "analyzers/dotnet/cs/_._": {} },
                    "build": { "buildTransitive/net10.0/_._": {} }
                  },
                  "Analyzer.Only/2.0.0": {
                    "type": "package"
                  }
                }
              },
              "libraries": {
                "Placeholder.Lib/1.0.0": {
                  "type": "package",
                  "path": "placeholder.lib/1.0.0",
                  "files": ["lib/net11.0/Placeholder.Lib.dll", "analyzers/dotnet/cs/_._", "buildTransitive/net10.0/_._"]
                },
                "Analyzer.Only/2.0.0": {
                  "type": "package",
                  "path": "analyzer.only/2.0.0",
                  "files": ["analyzers/dotnet/cs/Analyzer.Only.dll"]
                }
              },
              "packageFolders": { "/tmp/packages/": {} },
              "projectFileDependencyGroups": { "net11.0": ["Placeholder.Lib >= 1.0.0", "Analyzer.Only >= 2.0.0"] }
            }
            """;

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(assetsJson));
        var snapshot = AssetsInspector.ReadTargetAssets(stream, "/fixture/project.assets.json", "net11.0");

        Assert.AreEqual("/tmp/packages/", snapshot.PackageFolders.Single());

        var placeholder = snapshot.Packages["Placeholder.Lib"];
        Assert.IsEmpty(placeholder.AnalyzerAssets);
        Assert.IsEmpty(placeholder.PackageAnalyzerFiles);
        Assert.IsEmpty(placeholder.BuildAssets);
        Assert.HasCount(1, placeholder.CompileAssets);

        // Even when RestoreEnableAnalyzerAssets was off, PackageAnalyzerFiles detects real analyzer DLLs from libraries[].files.
        var analyzer = snapshot.Packages["Analyzer.Only"];
        Assert.AreEqual("analyzers/dotnet/cs/Analyzer.Only.dll", analyzer.PackageAnalyzerFiles.Single());
    }

    [TestMethod]
    public void PackageUsageOutcome_UnionDistinguishesUsedNonCodeUnusedAndDefault()
    {
        PackageUsageOutcome direct = new DirectAssemblyUsage(["Foo"]);
        PackageUsageOutcome nonCode = new NonCodePackageUsage("analyzer", "analyzers/dotnet/cs/A.dll");
        PackageUsageOutcome unused = new UnusedPackageUsage("unused");

        Assert.IsTrue(direct.CountsAsUsed);
        Assert.IsTrue(direct.IsCodeUsed);
        Assert.IsTrue(nonCode.CountsAsUsed);
        Assert.IsFalse(nonCode.IsCodeUsed);
        Assert.IsFalse(unused.CountsAsUsed);
        Assert.IsFalse(unused.IsCodeUsed);

        PackageUsageOutcome empty = default;
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = empty.CountsAsUsed);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = empty.IsCodeUsed);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = empty.ShortEvidence);
    }

    [TestMethod]
    public void RangeMinimum_ParsesNuGetVersionRanges()
    {
        Assert.AreEqual("8.0.1", ReleaseCatalog.RangeMinimum("[8.0.1, )"));
        Assert.AreEqual("1.2.3", ReleaseCatalog.RangeMinimum(">= 1.2.3"));
        Assert.AreEqual("1.2.3", ReleaseCatalog.RangeMinimum("> 1.2.3"));
        Assert.AreEqual("1.2.3", ReleaseCatalog.RangeMinimum("1.2.3"));
        Assert.IsNull(ReleaseCatalog.RangeMinimum("< 2.0.0"));
        Assert.IsNull(ReleaseCatalog.RangeMinimum("<= 2.0.0"));
        Assert.IsNull(ReleaseCatalog.RangeMinimum("(, 2.0.0)"));
        Assert.IsNull(ReleaseCatalog.RangeMinimum(""));
    }

    [TestMethod]
    public void ReadTargetAssets_DoesNotSilentlySelectDifferentRidWhenRidExplicitlyRequested()
    {
        const string assetsJson = """
            {
              "version": 3,
              "targets": {
                "net11.0/osx-arm64": {}
              },
              "libraries": {},
              "packageFolders": { "/tmp/packages/": {} },
              "projectFileDependencyGroups": { "net11.0": [] }
            }
            """;

        using var wrongRid = new MemoryStream(Encoding.UTF8.GetBytes(assetsJson));
        var error = Assert.ThrowsExactly<InspectionException>(() =>
            AssetsInspector.ReadTargetAssets(wrongRid, "/fixture/project.assets.json", "net11.0", "linux-x64"));
        Assert.AreEqual("target-not-found", error.Code);

        using var noRid = new MemoryStream(Encoding.UTF8.GetBytes(assetsJson));
        var selected = AssetsInspector.ReadTargetAssets(noRid, "/fixture/project.assets.json", "net11.0");
        Assert.AreEqual("osx-arm64", selected.Graph.RuntimeIdentifier);
    }

    [TestMethod]
    public void ConditionalAttributeScanner_HandlesTargetNamedAliasQualifierAndCollectionExpressions()
    {
        var aliasSource = Source("Alias.cs", """
            using type = JetBrains.Annotations;
            [type::PublicAPI]
            public sealed class Exported { }
            """);
        var aliasMatch = ConditionalAttributeScanner.FindFirstMatch([aliasSource], [], new Dictionary<string, string>(StringComparer.Ordinal), JetBrainsLike);
        Assert.IsNotNull(aliasMatch);
        Assert.AreEqual("PublicAPI", aliasMatch.AttributeName);

        var collectionExpressions = Source("Collections.cs", """
            using JetBrains.Annotations;
            public sealed class C
            {
                public object M(bool cond, int PublicAPI)
                {
                    int[] a = cond ? [PublicAPI] : [];
                    int[][] b = [[PublicAPI]];
                    int[][] c = new[] { [PublicAPI] };
                    return (a, b, c);
                }
            }
            """);
        Assert.IsNull(ConditionalAttributeScanner.FindFirstMatch([collectionExpressions], [], new Dictionary<string, string>(StringComparer.Ordinal), JetBrainsLike));
    }

    [TestMethod]
    public void UnusedText_CollapsesAdvisoryTransitiveBloatToOneSummaryLine()
    {
        var report = new UnusedReport(
            "/repo/Sample.slnx",
            "/repo",
            "pass",
            Gate: false,
            Configuration: null,
            Framework: null,
            ProjectsInspected: 2,
            new UnusedCounts(0, 0, 0, 0, 0, 0, 3, 0),
            [
                new UnusedFinding(UnusedInspector.TransitiveBloat, "advisory", false, "Microsoft.ApplicationInsights", "2.23.0", "Tests/Tests.csproj", 0, "telemetry")
                {
                    BloatKind = "telemetry",
                    Reason = "telemetry / Application Insights package in dependency graph",
                    WhyPath = ["Tests/Tests.csproj", "Microsoft.Testing.Extensions.Telemetry/2.5.3", "Microsoft.ApplicationInsights/2.23.0"],
                    Recommendation = "Prune Microsoft.Testing.Extensions.Telemetry"
                },
                new UnusedFinding(UnusedInspector.TransitiveBloat, "advisory", false, "System.Windows.Extensions", "8.0.0", "App/App.csproj", 0, "os-specific")
                {
                    BloatKind = "os-specific",
                    Reason = "Windows/OS-specific transitive package in platform-neutral net11.0 project",
                    WhyPath = ["App/App.csproj", "System.Windows.Extensions/8.0.0"],
                    Recommendation = "Inspect the why chain"
                },
                new UnusedFinding(UnusedInspector.TransitiveBloat, "advisory", false, "Legacy.Helper", "1.0.0", "App/App.csproj", 0, "older-tfm")
                {
                    BloatKind = "older-tfm",
                    AssetFramework = "net8.0",
                    Reason = "transitive package selects older net8.0 assets in net11.0 project",
                    WhyPath = ["App/App.csproj", "Legacy.Helper/1.0.0"],
                    Recommendation = "Inspect the why chain"
                }
            ],
            [],
            [],
            []);

        var rendered = UnusedText.Render(report);

        Assert.Contains("advisory transitive bloat (3): 1 older-tfm, 1 os-specific, 1 telemetry  (--json lists each package and why chain; does not fail --gate)\n", rendered);
        Assert.DoesNotContain("    evidence:", rendered);
        Assert.DoesNotContain("    why:", rendered);
        Assert.DoesNotContain("    action:", rendered);
        Assert.EndsWith("\nPASS  no dead, over-scoped, fan-out, or actionable bloated dependencies; 3 advisory transitive bloat findings", rendered);
    }

    [TestMethod]
    public void BuildRequiredHint_FindsSiblingConfigurationForArtifactsAndReverseDirection()
    {
        var root = PathSpelling.RealPath(Directory.CreateDirectory(
            Path.Combine(context.TestTempDirectory!, "build-hint-" + Guid.NewGuid().ToString("N"))).FullName);

        var artifactsRelease = Path.Combine(root, "artifacts", "bin", "App", "release_net11.0", "App.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(artifactsRelease)!);
        File.WriteAllText(artifactsRelease, "");
        var missingArtifactsDebug = Path.Combine(root, "artifacts", "bin", "App", "debug_net11.0", "App.dll");
        Assert.Contains("-c Release", UnusedInspector.BuildRequiredHint(missingArtifactsDebug, configuration: null));

        var artifactsDebug = Path.Combine(root, "artifacts", "bin", "Other", "debug_net11.0", "Other.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(artifactsDebug)!);
        File.WriteAllText(artifactsDebug, "");
        var missingArtifactsRelease = Path.Combine(root, "artifacts", "bin", "Other", "release_net11.0", "Other.dll");
        Assert.Contains("-c Debug", UnusedInspector.BuildRequiredHint(missingArtifactsRelease, configuration: "Release"));

        var classicDebug = Path.Combine(root, "src", "Classic", "bin", "Debug", "net11.0", "Classic.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(classicDebug)!);
        File.WriteAllText(classicDebug, "");
        var missingClassicRelease = Path.Combine(root, "src", "Classic", "bin", "Release", "net11.0", "Classic.dll");
        Assert.Contains("-c Debug", UnusedInspector.BuildRequiredHint(missingClassicRelease, configuration: "Release"));

        var nestedDebugParent = Path.Combine(root, "debug", "artifacts", "bin", "App", "release_net11.0", "App.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(nestedDebugParent)!);
        File.WriteAllText(nestedDebugParent, "");
        var missingUnderDebugParent = Path.Combine(root, "debug", "artifacts", "bin", "App", "debug_net11.0", "App.dll");
        Assert.Contains("-c Release", UnusedInspector.BuildRequiredHint(missingUnderDebugParent, configuration: null));

        // Ancestor `debug` folder must not override a deeper `release_net11.0` segment when configuration is null.
        var decoyReleaseParent = Path.Combine(root, "release", "artifacts", "bin", "Deep", "release_net11.0", "Deep.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(decoyReleaseParent)!);
        File.WriteAllText(decoyReleaseParent, "");
        var missingDeepRelease = Path.Combine(root, "debug", "artifacts", "bin", "Deep", "release_net11.0", "Deep.dll");
        Assert.AreEqual(" (`dotnet build`)", UnusedInspector.BuildRequiredHint(missingDeepRelease, configuration: null));
    }

    [TestMethod]
    public void CliText_SdkLabel_FormatsUnpinnedMatchingAndRolledForwardPins()
    {
        Assert.AreEqual("SDK 11.0.101", CliText.SdkLabel("11.0.101", globalJson: null, pinnedSdkVersion: null));
        Assert.AreEqual("SDK 11.0.101", CliText.SdkLabel("11.0.101", globalJson: "global.json", pinnedSdkVersion: null));
        Assert.AreEqual("SDK 11.0.101, pinned by global.json", CliText.SdkLabel("11.0.101", globalJson: "global.json", pinnedSdkVersion: "11.0.101"));
        Assert.AreEqual("SDK 11.0.101 (global.json pins 11.0.100)", CliText.SdkLabel("11.0.101", globalJson: "global.json", pinnedSdkVersion: "11.0.100"));
    }
}
