using System.Text.RegularExpressions;
using RefTrace.Metadata;

namespace RefTrace.Tests;

// An empty answer reads as a clean one. So every command takes a name the way people write it, says when nothing has that
// name, and refuses a DLL without code instead of finding nothing in it.
[TestClass]
public sealed partial class TypeNameTests(TestContext context)
{
    // The rule as it was typed.
    [GeneratedRegex(@"\[[^\]]*=>[^\]]*\]")]
    private static partial Regex Rule();

    private static readonly string s_old = DiffTruthTableTests.Build("Old");
    private static readonly string s_new = DiffTruthTableTests.Build("New");
    private static readonly string s_reference = ReferenceOf(s_old);

    private static string ReferenceOf(string built) => Path.Combine(
        Path.GetDirectoryName(built)!.Replace($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal),
        "ref", Path.GetFileName(built));

    private Task<(int Exit, string Output, string Error)> RunAsync(string line)
        => Fixtures.RunCliAsync(context, [.. line.Split(' ').Select(part => part.Replace("<old>", s_old, StringComparison.Ordinal).Replace("<new>", s_new, StringComparison.Ordinal).Replace("<ref>", s_reference, StringComparison.Ordinal))]);

    [TestMethod]
    [DataRow("assembly <old> --type RefTrace.Diff.InsideLambda+Box`1", "assembly <old> --type Box")]
    [DataRow("assembly <old> --type RefTrace.Diff.InsideLambda+Box`1", "assembly <old> --type Box`1")]
    [DataRow("diff <old> <new> --type RefTrace.Diff.MovedCall", "diff <old> <new> --type MovedCall")]
    [DataRow("diff <old> <new> --type RefTrace.Diff.AddedType", "diff <old> <new> --type AddedType")]
    [DataRow("diff <old> <new> --type RefTrace.Diff.RemovedType", "diff <old> <new> --type RemovedType")]
    [DataRow("effects <old> --type RefTrace.Diff.MovedCall", "effects <old> --type MovedCall")]
    [DataRow("effects <old> --type MovedCall --method Size", "effects <old> --method RefTrace.Diff.MovedCall.Size")]
    [DataRow("shapes <old> --type RefTrace.Diff.MovedCall", "shapes <old> --type MovedCall")]
    [DataRow("effects <new> --since <old> --type RefTrace.Diff.RemovedType", "effects <new> --since <old> --type RemovedType")]
    [DataRow("layers <old> --forbid RefTrace.Diff.MovedCall=>System.IO.*", "layers <old> --forbid RefTrace.Diff.MovedCall=>System.IO")]
    [DataRow("layers <old> --forbid RefTrace.Diff.InsideLambda*=>System.Linq", "layers <old> --forbid RefTrace.Diff.InsideLambda=>System.Linq")]
    public async Task Name_IsReadAsPeopleWriteIt(string inFull, string asWritten)
    {
        var expected = await RunAsync(inFull + " --plain");
        var actual = await RunAsync(asWritten + " --plain");

        Assert.AreEqual((expected.Exit, ""), (actual.Exit, actual.Error));
        Assert.AreEqual(Rule().Replace(expected.Output, "[rule]"), Rule().Replace(actual.Output, "[rule]"));
    }

    [TestMethod]
    [DataRow("assembly <old> --type movedcall", "No public type matches --type 'movedcall'. Write the type's own name")]
    [DataRow("diff <old> <new> --type movedcall", "No type matches --type 'movedcall'. Write the type's own name")]
    [DataRow("effects <old> --type movedcall", "No scanned method matches --type 'movedcall'. Write the type's own name")]
    [DataRow("effects <old> --type MovedC*", "No scanned method matches --type 'MovedC*'.")]
    [DataRow("effects <old> --since <ref>", "This is a reference assembly: it has signatures and no code.")]
    [DataRow("effects <old> --method Sise", "No scanned method matches --method 'Sise'. Write the method's name alone")]
    [DataRow("effects <old> --since <new> --type movedcall", "No scanned method matches --type 'movedcall'.")]
    [DataRow("shapes <old> --type movedcall", "No type matches --type 'movedcall'. Write the type's own name")]
    [DataRow("layers <old> --namespace RefTrace.Dif", "No scanned namespace matches --namespace 'RefTrace.Dif'.")]
    [DataRow("layers <old> --forbid RefTrace.Dif=>System", "No scanned type is in 'RefTrace.Dif', the left side of --forbid 'RefTrace.Dif=>System'.")]
    [DataRow("effects <ref>", "This is a reference assembly: it has signatures and no code.")]
    [DataRow("layers <ref>", "This is a reference assembly: it has signatures and no code.")]
    [DataRow("aot inspect <ref>", "This is a reference assembly: it has signatures and no code.")]
    [DataRow("reflection <ref>", "This is a reference assembly: it has signatures and no code.")]
    [DataRow("shapes <ref>", "This is a reference assembly: it has signatures and no code.")]
    public async Task NothingToLookAt_IsAnErrorAndNoCleanAnswer(string line, string message)
    {
        var result = await RunAsync(line);

        Assert.AreEqual(2, result.Exit, result.Output);
        Assert.Contains(message, result.Error);
    }

    // Nothing in a reference assembly calls anything, so every private method of it looked dead.
    [TestMethod]
    public void Diff_OfReferenceAssemblies_ComparesWhatIsDeclared()
    {
        var report = DiffInspector.CompareAssemblies(s_reference, ReferenceOf(s_new));

        var result = report.Assemblies.Single();
        Assert.IsEmpty(result.EffectChanges);
        Assert.IsEmpty(result.ShapeChanges);
        Assert.IsEmpty(result.LayerChanges);
        Assert.Contains("RefTrace.Diff.AddedType", result.ApiChanges.Select(static change => change.Name));
    }
}
