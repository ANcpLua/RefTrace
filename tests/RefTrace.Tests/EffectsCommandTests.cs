using System.Text.Json;
using System.Text.RegularExpressions;
using RefTrace.Core;
using RefTrace.EffectsFixture;
using RefTrace.Metadata;

namespace RefTrace.Tests;

[TestClass]
public sealed partial class EffectsCommandTests(TestContext context)
{
    private const string Namespace = "RefTrace.EffectsFixture.";
    private const string Orders = "RefTrace.EffectsSince.Orders.";
    private static readonly string Fixture = typeof(EffectsAttribute).Assembly.Location;

    // How MSBuild takes a line of an Exec task for an error: CanonicalError in Microsoft.Build.Utilities.
    [GeneratedRegex(@"^\s*(?<origin>.+)\((?<line>\d+),(?<column>\d+)\)\s*:\s*error\s+(?<code>[^: ]+)\s*:\s*(?<text>.*)$")]
    private static partial Regex CanonicalError();

    [TestMethod]
    public async Task Pure_PassesForAPureTypeAndFailsWithTheSourceLine()
    {
        var pass = await Fixtures.RunCliAsync(context, "effects", Fixture, "--type", Namespace + "Own", "--pure");
        Assert.AreEqual(0, pass.Exit, pass.Output);
        Assert.Contains("PASS: 0 forbidden effects", pass.Output);

        var fail = await Fixtures.RunCliAsync(context, "effects", Fixture, "--type", Namespace + "Clocks", "--method", "ByInterface", "--pure");
        Assert.AreEqual(1, fail.Exit);
        var error = CanonicalError().Match(fail.Output.Split('\n')[0]);
        Assert.IsTrue(error.Success, fail.Output);
        Assert.AreEqual("effects-non-determinism", error.Groups["code"].Value);
        Assert.AreEqual("Outside.cs", Path.GetFileName(error.Groups["origin"].Value));
        var source = await File.ReadAllLinesAsync(error.Groups["origin"].Value, context.CancellationToken);
        Assert.Contains("ByInterface(IClock clock)", source[int.Parse(error.Groups["line"].Value, System.Globalization.CultureInfo.InvariantCulture) - 1]);
        Assert.Contains($"can have the effect non-determinism through {Namespace}SystemClock.get_Now (possible: {Namespace}IClock.get_Now)", error.Groups["text"].Value);
    }

    // A PASS over one project of a solution says nothing about what the others do.
    [TestMethod]
    public async Task Text_BeginsWithTheSummaryAndNamesTheProjectsThatWereNotRead()
    {
        var result = await Fixtures.RunCliAsync(context, "effects", typeof(RefTrace.Cli.CliApplication).Assembly.Location, "--type", "DiffInputParser");
        var lines = result.Output.Split('\n');

        Assert.StartsWith("RefTrace.Cli: ", lines[0]);
        Assert.StartsWith("Not read, so what they do is missing here: RefTrace.", lines[1]);
        Assert.Contains("RefTrace.Metadata", lines[1]);
        Assert.DoesNotContain("System.CommandLine", lines[1]);
        Assert.StartsWith("Methods by what they touch: ", lines[2]);
    }

    [TestMethod]
    public async Task Gate_RefusesASelectionThatMatchesNothing()
    {
        var typo = await Fixtures.RunCliAsync(context, "effects", Fixture, "--type", Namespace + "Own", "--type", "Nowhere.*", "--pure");
        Assert.AreEqual(2, typo.Exit);
        Assert.Contains("No scanned method matches --type 'Nowhere.*'", typo.Error);
        var method = await Fixtures.RunCliAsync(context, "effects", Fixture, "--method", "Nothing", "--forbid", "network");
        Assert.AreEqual(2, method.Exit);
    }

    [TestMethod]
    public async Task WithoutPdb_TheAssemblyStandsInForTheLine()
    {
        var folder = Directory.CreateTempSubdirectory("reftrace-effects-");
        try
        {
            var copy = Path.Combine(folder.FullName, Path.GetFileName(Fixture));
            File.Copy(Fixture, copy);
            var result = await Fixtures.RunCliAsync(context, "effects", copy, "--type", Namespace + "Printing", "--method", "Read", "--pure");
            Assert.AreEqual(1, result.Exit);
            Assert.StartsWith($"{copy} : error effects-filesystem: {Namespace}Printing.Read(String) has the effect filesystem: ", result.Output);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void InvariantGlobalization_MakesTheCultureNoEffect()
    {
        var folder = Directory.CreateTempSubdirectory("reftrace-effects-");
        try
        {
            var copy = Path.Combine(folder.FullName, Path.GetFileName(Fixture));
            File.Copy(Fixture, copy);
            EffectsQuery query = new() { Types = [Namespace + "Cultures"], Method = "Format" };
            Assert.IsFalse(EffectsInspector.Read([copy], query).Methods.Single().PureInScannedAssemblies);
            File.WriteAllText(Path.ChangeExtension(copy, ".runtimeconfig.json"),
                """{ "runtimeOptions": { "configProperties": { "System.Globalization.Invariant": true } } }""");
            Assert.IsTrue(EffectsInspector.Read([copy], query).Methods.Single().PureInScannedAssemblies);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void Path_NamesEachStepAndPrefersACertainOne()
    {
        var report = EffectsInspector.Read([Fixture], new() { Types = [Namespace + "Arguments", Namespace + "Counter", Namespace + "Dispatch"] });
        var helper = Finding(report, "ThroughHelper");
        Assert.IsFalse(helper.IsDirect);
        Assert.IsFalse(helper.IsPossible);
        Assert.AreEqual($"{Namespace}Arguments.ThroughHelper -> {Namespace}Arguments.AddTo", string.Join(" -> ", helper.WitnessPath));
        Assert.AreEqual("List`1.Add changes list.", helper.Evidence.Reason);
        Assert.AreEqual("Memory.cs", Path.GetFileName(helper.Evidence.Location?.File));

        // The generated MoveNext is the method's own body.
        var later = Finding(report, "AddLaterInStateMachine");
        Assert.IsTrue(later.IsDirect);
        Assert.HasCount(1, later.WitnessPath);
        Assert.AreEqual("Writes field _count of this.", later.Evidence.Reason);

        var dispatched = Finding(report, "ByBaseClass");
        Assert.IsTrue(dispatched.IsPossible);
        Assert.AreEqual($"{Namespace}FileShape.ReadName (possible: {Namespace}Shape.ReadName)", dispatched.WitnessPath[^1]);
    }

    private static MethodEffectFinding Finding(EffectsReport report, string method) => report.Methods.Single(m => m.Method == method).Findings.Single();

    [TestMethod]
    public void Purity_CountsTheSelectedMethodsOfEachAssembly()
    {
        var report = EffectsInspector.Read([Fixture, OrdersPath("New")], new() { Types = [Namespace + "Hazards", "RefTrace.EffectsSince.*"] });
        Assert.HasCount(2, report.Purity);
        foreach (var assembly in report.Purity)
        {
            var methods = report.Methods.Where(m => m.Assembly == assembly.Assembly).ToArray();
            Assert.AreEqual(methods.Length, assembly.Methods);
            Assert.AreEqual(methods.Count(m => m.Findings.Count == 0), assembly.PureMethods);
        }
        Assert.AreEqual(new AssemblyPurity("RefTrace.EffectsSince", 10, 3), report.Purity[1]);
        Assert.AreEqual(0.3, report.Purity[1].PureShare);
    }

    [TestMethod]
    public void Read_RefusesTheSameAssemblyTwice()
        => Assert.AreEqual("invalid-argument", Assert.ThrowsExactly<InspectionException>(() => EffectsInspector.Read([Fixture, Fixture], new())).Code);

    // --- Since -------------------------------------------------------------------------------------------------

    private static string OrdersPath(string version)
    {
        var configuration = Path.GetFileName(Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar))!;
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "RefTrace.EffectsSinceFixture." + version, configuration, "RefTrace.EffectsSince.dll"));
    }

    [TestMethod]
    public void Since_ListsWhatEachMethodGainedAndLost()
    {
        var report = EffectsInspector.Read([OrdersPath("New")], new() { Since = [OrdersPath("Old")] });
        var changes = report.Changes!.Methods;
        // Local.Log is unchanged, although its type's compiled name differs. The methods that have the new effect themselves come first, then their callers, then what was lost.
        CollectionAssert.AreEqual(new[]
        {
            $"changed {Orders}Fill(System.Collections.Generic.List`1) +mutates-argument",
            $"added {Orders}Lines(String) +filesystem",
            $"changed {Orders}Total(System.Collections.Generic.IReadOnlyList`1) +environment",
            $"changed {Orders}Discounted(System.Collections.Generic.IReadOnlyList`1) +environment",
            $"changed {Orders}IsDue(System.DateTimeOffset,System.DateTimeOffset) -non-determinism",
            $"removed {Orders}Print(String) -environment"
        }, changes.Select(c => $"{c.Change} {c.Signature} {string.Concat(c.Gained.Select(g => "+" + g.Category))}{string.Concat(c.Lost.Select(l => "-" + l.Category))}").ToArray());
        Assert.AreEqual($"{Orders}Discounted -> {Orders}Total", string.Join(" -> ", changes[3].Gained[0].WitnessPath));
        Assert.HasCount(5, report.Methods);
        Assert.AreEqual(10, report.MethodsScanned);
    }

    [TestMethod]
    public async Task Since_FailsOnlyForGainedEffects()
    {
        var folder = Path.GetDirectoryName(OrdersPath("Old"))!;
        var gained = await Fixtures.RunCliAsync(context, "effects", OrdersPath("New"), "--since", folder, "--forbid", "filesystem");
        Assert.AreEqual(1, gained.Exit, gained.Error);
        Assert.Contains("error effects-filesystem", gained.Output);
        Assert.Contains("  - non-determinism", gained.Output);
        // Fill(List<int>) changed its argument before, too.
        var kept = await Fixtures.RunCliAsync(context, "effects", OrdersPath("New"), "--since", folder, "--pure", "--method", "IsDue");
        Assert.AreEqual(0, kept.Exit, kept.Output);

        using var json = JsonDocument.Parse((await Fixtures.RunCliAsync(context, "effects", OrdersPath("New"), "--since", folder, "--json")).Output);
        Assert.AreEqual(6, json.RootElement.GetProperty("data").GetProperty("changes").GetProperty("methods").GetArrayLength());
    }

    [TestMethod]
    public void Since_FindsNoChangeInTheSameAssembly()
        => Assert.IsEmpty(EffectsInspector.Read([Fixture], new() { Since = [Fixture] }).Changes!.Methods);

    [TestMethod]
    public void Since_KeepsTheEffectsOfAssembliesWithoutAnOldBuild()
    {
        // The tests call into RefTrace.Metadata. With an old build of the tests alone, what they call there is unchanged.
        var tests = typeof(EffectsCommandTests).Assembly.Location;
        var metadata = typeof(EffectsInspector).Assembly.Location;
        var report = EffectsInspector.Read([tests, metadata], new() { Types = ["RefTrace.Tests.EffectsFixtureTests"], Since = [tests] });
        Assert.IsTrue(report.Purity[0].PureMethods < report.Purity[0].Methods, "The type has to call something with an effect.");
        Assert.IsEmpty(report.Changes!.Methods);
    }

    [TestMethod]
    public async Task Since_CountsAnAssemblyWithoutAnOldBuildAsNew()
    {
        // A gate that skipped a new project would pass without having looked at it.
        var result = await Fixtures.RunCliAsync(context, "effects", OrdersPath("New"), Fixture, "--since", OrdersPath("Old"),
            "--type", Namespace + "Printing", "--pure");
        Assert.AreEqual(1, result.Exit);
        Assert.Contains($"{Namespace}Printing.Read(String) (added)", result.Output);
        Assert.Contains("--since has no old build of RefTrace.EffectsFixture, so every method there counts as added.", result.Output);
    }

    [TestMethod]
    public async Task Since_RefusesAnotherAssembly()
    {
        var other = await Fixtures.RunCliAsync(context, "effects", OrdersPath("New"), "--since", Fixture);
        Assert.AreEqual(2, other.Exit);
        Assert.Contains("which is not among the scanned assemblies", other.Error);
    }
}
