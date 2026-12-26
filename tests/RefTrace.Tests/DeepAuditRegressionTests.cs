using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Xml.Linq;
using RefTrace.Build;
using RefTrace.Cli;
using RefTrace.Core;
using RefTrace.Metadata;

namespace RefTrace.Tests;

[TestClass]
public sealed class DeepAuditRegressionTests(TestContext context)
{
    private static readonly string SelfAssembly = typeof(DeepAuditRegressionTests).Assembly.Location;

    private static EffectsReport AnalyzeFixtures(string typeName)
        => EffectsInspector.Read([SelfAssembly], new() { Types = [typeName] });

    private static MethodEffectSummary Method(EffectsReport report, string methodName)
        => report.Methods.Single(m => m.Method == methodName);

    [TestMethod]
    public void Effects_ExplicitBlockingWaitInsideAsyncMethod_ReportsSyncOverAsync()
    {
        var report = AnalyzeFixtures("*AsyncBlockingFixtures");
        var resultAccess = Method(report, nameof(AsyncBlockingFixtures.ResultInsideAsync));
        var waitCall = Method(report, nameof(AsyncBlockingFixtures.WaitInsideAsync));
        var proper = Method(report, nameof(AsyncBlockingFixtures.ProperAwaitAsync));

        Assert.IsTrue(resultAccess.Findings.Any(e => e.Category == "sync-over-async"),
            "Task<T>.Result inside async method must report sync-over-async.");
        Assert.IsTrue(waitCall.Findings.Any(e => e.Category == "sync-over-async"),
            "Task.Wait() inside async method must report sync-over-async.");
        Assert.IsTrue(proper.PureInScannedAssemblies, "Plain await inside async method must remain pure.");
    }

    [TestMethod]
    public void Effects_ConvertAndInterpolatedHandlerNullProvider_ReportCultureRead()
    {
        var report = AnalyzeFixtures("*CultureAuditFixtures");
        var convertNull = Method(report, nameof(CultureAuditFixtures.ConvertDoubleNull));
        var convertInvariant = Method(report, nameof(CultureAuditFixtures.ConvertDoubleInvariant));
        var handlerMaybeNull = Method(report, nameof(CultureAuditFixtures.InterpolatedMaybeNull));

        Assert.IsTrue(convertNull.Findings.Any(e => e.Category == "environment"),
            "Convert.ToDouble(s, null) must report environment/culture-read.");
        Assert.IsTrue(convertInvariant.PureInScannedAssemblies, "Convert.ToDouble(s, InvariantCulture) must remain pure.");
        Assert.IsTrue(handlerMaybeNull.Findings.Any(e => e.Category == "environment"),
            "string.Create(maybeNullProvider, $\"{d}\") must report environment/culture-read.");
    }

    [TestMethod]
    public void Effects_CovarianceStreamSpanAndFinallyOut_ReportMutations()
    {
        var report = AnalyzeFixtures("*MutationAuditFixtures");

        Assert.IsFalse(Method(report, nameof(MutationAuditFixtures.MutateViaCovariantStringCast)).PureInScannedAssemblies,
            "Casting object[] to string[] and writing an element must report argument mutation.");
        Assert.IsFalse(Method(report, nameof(MutationAuditFixtures.DrainStreamSync)).PureInScannedAssemblies,
            "Stream.CopyTo advances source stream position and must report receiver mutation.");
        Assert.IsFalse(Method(report, nameof(MutationAuditFixtures.DrainStreamAsync)).PureInScannedAssemblies,
            "Stream.CopyToAsync advances source stream position and must report receiver mutation.");
        Assert.IsFalse(Method(report, nameof(MutationAuditFixtures.LowerSpanIntoDestination)).PureInScannedAssemblies,
            "MemoryExtensions.ToLowerInvariant writes to destination Span<char>.");
        Assert.IsFalse(Method(report, nameof(MutationAuditFixtures.ReplaceSpanFourArgs)).PureInScannedAssemblies,
            "MemoryExtensions.Replace(Span<T>, T, T, comparer) mutates parameter 0.");
        Assert.IsFalse(Method(report, nameof(MutationAuditFixtures.SortSecondSpan)).PureInScannedAssemblies,
            "MemoryExtensions.Sort(keys, items) mutates both spans.");
        Assert.IsTrue(Method(report, nameof(MutationAuditFixtures.ReadOnlySpanIndexOf)).PureInScannedAssemblies,
            "MemoryExtensions.IndexOf on Span<char> does not mutate and must remain pure.");
        Assert.IsFalse(Method(report, nameof(MutationAuditFixtures.MemoryMarshalWriteSpan)).PureInScannedAssemblies,
            "MemoryMarshal.Write writes into destination Span<byte>.");
        Assert.IsFalse(Method(report, nameof(MutationAuditFixtures.MutateAfterFinallyOut)).PureInScannedAssemblies,
            "Out variable assigned via ldloca inside finally must propagate to mutation after finally.");
    }

    [TestMethod]
    public void Reflection_AssemblyLoadContextMethods_AreClassified()
    {
        var report = ReflectionInspector.Read(SelfAssembly);
        var hits = report.Findings.Where(f => f.Caller.Contains(nameof(ReflectionAuditFixtures), StringComparison.Ordinal)).ToArray();

        Assert.IsTrue(hits.Any(f => f.TargetMember == "LoadFromNativeImagePath" && f.Category == "assembly-loading"),
            "AssemblyLoadContext.LoadFromNativeImagePath must be classified as assembly-loading.");
        Assert.IsTrue(hits.Any(f => f.TargetMember == "LoadFromAssemblyName" && f.Category == "assembly-loading"),
            "AssemblyLoadContext.LoadFromAssemblyName must be classified as assembly-loading.");
    }

    [TestMethod]
    public void ApiComparison_DuplicateTypeAddedInSecondAssembly_KeepsOriginalUnchanged()
    {
        var sharedType = new ApiType("MyNs.Shared", "class", [], "System.Object", [], []) { Modifiers = ["public"] };
        var libA = new PackageAssembly("lib/net10.0/LibA.dll", new("LibA", "1.0.0.0", "neutral", ""), ".NETCoreApp,Version=v10.0", null, false, [sharedType]);
        var libB = new PackageAssembly("lib/net10.0/LibB.dll", new("LibB", "1.0.0.0", "neutral", ""), ".NETCoreApp,Version=v10.0", null, false, [sharedType]);

        var changes = ApiComparison.Compare([libA], [libA, libB]);
        var change = Assert.ContainsSingle(changes);
        Assert.AreEqual("MyNs.Shared (LibB)", change.Name);
        Assert.AreEqual("added", change.Change);
    }

    [TestMethod]
    public void SourceSuppressions_HandlesNamedOnlySuppressMessageUnicodeEscapesAndConditionalRestore()
    {
        var named = SourceSuppressions.Read("Sample.cs", """
            using System.Diagnostics.CodeAnalysis;
            [SuppressMessage(category: "Design", checkId: "CA1000")]
            [SuppressMessage()]
            [SuppressMessage("Design", "\u0043A1001")]
            public class Sample { }
            """).Suppressions;

        Assert.HasCount(3, named);
        Assert.AreEqual("CA1000", named[0].Id);
        Assert.AreEqual("?", named[1].Id);
        Assert.AreEqual("CA1001", named[2].Id);

        var pragmas = SourceSuppressions.Read("Conditional.cs", """
            #pragma warning disable CS0168
            #if DEBUG
            #pragma warning restore CS0168
            #endif
            class C { void M() { int x; } }
            """).Suppressions;

        var pragma = Assert.ContainsSingle(pragmas);
        Assert.AreEqual("CS0168", pragma.Id);
        Assert.AreEqual(int.MaxValue, pragma.EndLine);
    }

    [TestMethod]
    public void ProjectSuppressions_GlobAndConfigParsing_HandleZeroDirDoubleStarTabsAndItemComments()
    {
        Assert.IsTrue(ProjectSuppressions.Glob("tests/**/*.cs").IsMatch("tests/FooTests.cs"));
        Assert.IsTrue(ProjectSuppressions.Glob("tests/**/*.cs").IsMatch("tests/Unit/FooTests.cs"));
        Assert.IsTrue(ProjectSuppressions.Glob("**/*.cs").IsMatch("Program.cs"));
        Assert.IsTrue(ProjectSuppressions.Glob("*.{cs,{fs,vb}}").IsMatch("A.vb"));
        Assert.IsTrue(ProjectSuppressions.Glob(@"\[foo\].cs").IsMatch("[foo].cs"));

        var root = Path.Combine(context.TestTempDirectory!, "audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        var editorConfig = Path.Combine(root, ".editorconfig");
        File.WriteAllText(editorConfig, "is_global\t=\ttrue # note\ndotnet_diagnostic.CA1000.severity = none\t# reason\n");
        Assert.IsTrue(ProjectSuppressions.IsGlobal(editorConfig));
        var keys = ProjectSuppressions.Keys(editorConfig);
        Assert.AreEqual("none", Assert.ContainsSingle(keys).Value);

        var globalConfig = Path.Combine(root, ".globalconfig");
        File.WriteAllText(globalConfig, "is_global = false\n");
        Assert.IsFalse(ProjectSuppressions.IsGlobal(globalConfig));

        var proj = Path.Combine(root, "App.csproj");
        File.WriteAllText(proj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><nowarn>CS0168</nowarn></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Foo" Version="1.0"><NoWarn>NU1701</NoWarn></PackageReference> <!-- unavoidable until Foo > 2.0: ok -->
              </ItemGroup>
            </Project>
            """);
        var entries = ProjectSuppressions.NoWarnEntries(proj, root).ToArray();
        Assert.HasCount(2, entries);
        Assert.AreEqual("CS0168", entries[0].Id);
        Assert.AreEqual("NU1701", entries[1].Id);
        Assert.AreEqual("unavoidable until Foo > 2.0: ok", entries[1].Annotation);
    }

    [TestMethod]
    public void ProjectInputs_ReadSolution_OpensPathContainingHash()
    {
        var folder = Path.Combine(context.TestTempDirectory!, "C#-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var slnx = Path.Combine(folder, "App.slnx");
        var csproj = Path.Combine(folder, "App.csproj");
        File.WriteAllText(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(slnx, "<Solution><Project Path=\"App.csproj\" /></Solution>");

        var projects = ProjectInputs.FindProjects(slnx);
        Assert.AreEqual(Path.GetFullPath(csproj), Assert.ContainsSingle(projects));
    }

    [TestMethod]
    public void SuppressionsInspector_MeasuringTargets_ProducesValidXmlWithAmpersandPath()
    {
        var xml = SuppressionsInspector.MeasuringTargets("/tmp/a&b;c$d");
        var doc = XDocument.Parse(xml);
        Assert.IsNotNull(doc.Root);
    }

    [TestMethod]
    public void DiagnosticRowsAndBuildEvents_PreserveDistinctSameLineFindingsAndUpgradeSeverity()
    {
        var build = new EngineFinding[]
        {
            new("warning", "CS0168", "A.cs", 10, "The variable 'x' is declared but never used"),
            new("warning", "CS0168", "A.cs", 10, "The variable 'y' is declared but never used")
        };
        var rider = new EngineFinding[]
        {
            new("warning", "CS0168", "A.cs", 10, "The variable 'x' is declared but never used") { RiderKind = "compiler" }
        };
        var joined = DiagnosticRows.Join(build, rider);
        Assert.HasCount(2, joined);
        Assert.IsTrue(joined.Any(r => r.Message.Contains("'y'", StringComparison.Ordinal) && r.InBuild && !r.InRider));

        var parsed = BuildEvents.Parse(
            """
            {"level":"warning","code":"CS0168","file":"A.cs","line":10,"message":"unused","project":"App.csproj"}
            {"level":"error","code":"CS0168","file":"A.cs","line":10,"message":"unused","project":"App.csproj"}
            """,
            "/repo");
        var single = Assert.ContainsSingle(parsed);
        Assert.AreEqual("error", single.Level);
    }

    [TestMethod]
    public void ConditionalAttributeScanner_MatchesEnclosingNamespaceAndAliasQualifier()
    {
        var attrs = new ConditionalAttributeType[]
        {
            new("MyOrg.Annotations", "MyOrg.Annotations.PublicAPIAttribute", "PublicAPIAttribute", "PublicAPI", ["DEBUG"])
        };

        var sameNs = ConditionalAttributeScanner.FindFirstMatch(
            [new("A.cs", new CSharpText("namespace MyOrg.Annotations;\n[PublicAPI]\npublic class C { }\n"))],
            [], new Dictionary<string, string>(StringComparer.Ordinal), attrs);
        Assert.IsNotNull(sameNs);
        Assert.AreEqual("PublicAPI", sameNs.AttributeName);

        var aliasQual = ConditionalAttributeScanner.FindFirstMatch(
            [new("B.cs", new CSharpText("using M = MyOrg;\n[M::Annotations.PublicAPI]\npublic class D { }\n"))],
            [], new Dictionary<string, string>(StringComparer.Ordinal), attrs);
        Assert.IsNotNull(aliasQual);
        Assert.AreEqual("PublicAPI", aliasQual.AttributeName);
    }

    [TestMethod]
    public async Task Cli_ApiVersionAsOption_SkipsOptionValuesBeforePackageId()
    {
        await using var output = new StringWriter();
        await using var error = new StringWriter();
        var exit = await CliApplication.RunAsync(["api", "--framework", "net9.0", "Newtonsoft.Json", "--version", "13.0.3"],
            output, error, null, context.CancellationToken);
        Assert.AreEqual(2, exit);
        Assert.Contains("ref api Newtonsoft.Json 13.0.3", error.ToString(), StringComparison.Ordinal);
    }

    [TestMethod]
    public void TerminalRenderer_DisclosesTruncationForLayersCyclesAndShapesTables()
    {
        var cycles = Enumerable.Range(0, 41).Select(i => new DependencyCycle("namespace", [$"N{i}", $"M{i}"])).ToArray();
        var layers = new LayersReport(["a.dll"], ["A"], 1, 1, true, [], [], cycles, [], []);
        using var layersWriter = new StringWriter();
        TerminalRenderer.Render("layers", layers, layersWriter);
        Assert.Contains("Showing the first 40 cycles", layersWriter.ToString(), StringComparison.Ordinal);

        var captives = Enumerable.Range(0, 41).Select(i => new CaptiveDependency($"IS{i}", $"S{i}", $"D{i}", "Scoped", [$"S{i}", $"D{i}"])).ToArray();
        var shapes = new ShapesReport(["a.dll"], ["A"], 1, 1, true, [], [], [], captives, [], [], [], []);
        using var shapesWriter = new StringWriter();
        TerminalRenderer.Render("shapes", shapes, shapesWriter);
        Assert.Contains("Showing the first 40 captive dependencies", shapesWriter.ToString(), StringComparison.Ordinal);
    }

    [TestMethod]
    public void Attribution_FromCopySkipsSuppressedResults_AndFromRiderMatchesLowercaseAll()
    {
        var lowered = new Suppression(ProjectSuppressions.EditorConfig, ".editorconfig", 5, "CA1000", "dotnet_diagnostic.CA1000.severity = none")
        {
            Section = "*.cs", Value = "none"
        };
        var comment = new Suppression(SourceSuppressions.ReSharper, "A.cs", 1, "all", "// ReSharper disable all")
        {
            EndLine = 10
        };
        var attribution = new Attribution([lowered, comment], []);

        var copyRecord = new SuppressionsInspector.BuildRecord(
            "/copy/App.csproj", "net10.0", new HashSet<string>(StringComparer.Ordinal), null, ["/copy/A.cs"], [],
            [new CompilerResult("CA1000", "warning", "/copy/A.cs", 4, "still pragma suppressed", "Pragma Directive", null)]);
        attribution.FromCopy(new SuppressionsInspector.BuildMeasurement([copyRecord], []), "/copy");
        Assert.IsEmpty(attribution.Silenced(lowered));

        attribution.FromRider([new EngineFinding("warning", "UnusedMember.Global", "A.cs", 5, "unused") { RiderKind = "inspection" }]);
        Assert.ContainsSingle(attribution.Silenced(comment));
    }

    public static class AsyncBlockingFixtures
    {
#pragma warning disable WD2002, MA0042 // fixture: explicit blocking waits inside async methods are the IL input EffectsInspectorTests reads
        public static async Task<int> ResultInsideAsync(Task<int> other)
        {
            await Task.Yield();
            return other.Result;
        }

        public static async Task WaitInsideAsync(Task other)
        {
            await Task.Yield();
            other.Wait();
        }
#pragma warning restore WD2002, MA0042

        public static async Task<int> ProperAwaitAsync(Task<int> other) => await other;
    }

    public static class CultureAuditFixtures
    {
        public static double ConvertDoubleNull(string s) => Convert.ToDouble(s, null);
        public static double ConvertDoubleInvariant(string s) => Convert.ToDouble(s, CultureInfo.InvariantCulture);

        public static string InterpolatedMaybeNull(double d, bool invariant)
        {
            IFormatProvider? p = invariant ? CultureInfo.InvariantCulture : null;
            return string.Create(p, $"{d}");
        }
    }

    public static class MutationAuditFixtures
    {
        public static void MutateViaCovariantStringCast(object[] arr)
        {
            var strings = (string[])arr;
            strings[0] = "mutated";
        }

        public static byte[] DrainStreamSync(Stream source)
        {
            using var copy = new MemoryStream();
            source.CopyTo(copy);
            return copy.ToArray();
        }

        public static async Task<byte[]> DrainStreamAsync(Stream source)
        {
            using var copy = new MemoryStream();
            await source.CopyToAsync(copy);
            return copy.ToArray();
        }

        public static int LowerSpanIntoDestination(ReadOnlySpan<char> src, Span<char> dst)
            => MemoryExtensions.ToLowerInvariant(src, dst);

        public static void ReplaceSpanFourArgs(Span<char> dst)
            => MemoryExtensions.Replace(dst, 'a', 'b', EqualityComparer<char>.Default);

        public static void SortSecondSpan(Span<int> values)
        {
            Span<int> keys = new int[values.Length];
            MemoryExtensions.Sort(keys, values);
        }

        public static int ReadOnlySpanIndexOf(Span<char> span)
            => MemoryExtensions.IndexOf(span, 'a');

        public static void MemoryMarshalWriteSpan(Span<byte> dest, int value)
            => MemoryMarshal.Write(dest, in value);

        public static void MutateAfterFinallyOut(Dictionary<string, List<int>> dict, string key)
        {
            List<int>? value;
            try
            {
            }
            finally
            {
                dict.TryGetValue(key, out value);
            }
            value?.Add(1);
        }
    }

    public static class ReflectionAuditFixtures
    {
        public static object LoadNative(string nativePath, string assemblyPath)
            => AssemblyLoadContext.Default.LoadFromNativeImagePath(nativePath, assemblyPath);

        public static object LoadByName(string name)
            => AssemblyLoadContext.Default.LoadFromAssemblyName(new(name));
    }
}
