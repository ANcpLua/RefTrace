using RefTrace.Core;

namespace RefTrace.Tests;

// What `ref diff` has to say about tests/RefTrace.DiffFixture: one row for each type there. The rows say what the C# source
// means and were written before the command ran for the first time. When a row is red, the comment in the type's source
// file says what differs and what makes it hard to see.
//
// A row names a method by what follows the type's name in the report. The spelling is that of `ref effects --since`:
// names from metadata, and parameter types without their type arguments. A lambda, a local function, an iterator and an
// async method count for the method a person wrote.
[TestClass]
public sealed class DiffTruthTableTests
{
    private const string Namespace = "RefTrace.Diff.";

    public static IEnumerable<TestDataRow<(string Type, string[] Changed, string[] Added, string[] Removed)>> Table { get; } =
    [
        // --- Nothing changed ---
        Row("CallerPath"),
        Row("FileLocal"),
        Row("FileLocalTwin"),
        Row("MovedMembers"),
        Row("RangeVariable"),
        Row("RenamedLocals"),

        // --- Something came or went, and the code beside it only has other tokens and other compiler names ---
        Row("AddedMethod", added: [".Newcomer(String)"]),
        Row("AddedType", added: [".Run(Int32)"]),
        Row("ChangedParameters", added: [".Send(String,Int32)"], removed: [".Send(String)"]),
        Row("CompilerHelpers", added: [".Joined(String,String)"]),
        Row("RemovedMethod", removed: [".Dropped(Int32)"]),
        Row("RemovedType", removed: [".Run(System.Guid)"]),
        Row("ShiftedCallSites", added: [".LengthOf(Object)"]),
        Row("ShiftedLambdas", changed: [".Filtered(Int32[])"], added: [".CountEven(Int32[])", ".Negative(Int32)", ".Negatives(Int32[])"]),
        Row("ShiftedLocalFunctions", added: [".Successor(Int32)"]),
        Row("ShiftedOverloads", changed: [".Twice(String[])"], added: [".Twice(Int64[])"]),
        Row("ShiftedStateMachines", changed: [".WaitAsync(System.Threading.Tasks.Task`1)"],
            added: [".AddedAsync(System.Threading.Tasks.Task`1)", ".AddedItems(Int32)"]),

        // --- One thing differs in each of these methods, and it counts ---
        Row("Accessors", changed:
        [
            ".get_Level()", ".get_Limit()", "+Money.op_Addition(RefTrace.Diff.Accessors+Money,RefTrace.Diff.Accessors+Money)"
        ]),
        Row("AnonymousTypes", changed: [".Answer(Int32)"]),
        Row("ArrayContents", changed: [".Mark()", ".Steps()", ".Weights()"]),
        Row("BesideTheInstructions", changed: [".Locked()", ".ProcessId()", ".Uncleared(Int32)"]),
        Row("CalledOverload", changed: [".Append(System.Text.StringBuilder)", ".Cut(System.Decimal)", ".Name(String)"]),
        Row("CallerLine", changed: [".Reworded()"]),
        Row("Callers", changed: [".Price(Int32)"]),
        Row("CatchBlocks", changed:
        [
            ".AddedFilter(String)", ".CaughtType(String)", ".Covered(String,String)", ".Filter(String)", ".Order(String)", ".Traded(String)"
        ]),
        Row("Comparison", changed: [".IsBefore(Int32,Int32)", ".IsWithin(Int32,Int32)", ".SumTo(Int32)"]),
        Row("Constants", changed: [".IsFull(Int32)", ".IsUrgent(RefTrace.Diff.Constants+Level)"]),
        Row("FunctionPointers", changed: [".Called(IntPtr,Int32)"]),
        Row("Initializers", changed:
        [
            "..cctor()", "+Backoff..ctor()", "+Backoff..ctor(String)", "+Rules..cctor()", "+Settings..ctor()", "+Settings..ctor(String)"
        ]),
        Row("Jumps", changed: [".Shift(Int32)", ".SumOfPositive(Int32[])"]),
        Row("LooksGenerated", changed:
        [
            ".Call()", ".Text()", "+Descending.System.Collections.Generic.IComparer<System.Int32>.Compare(Int32,Int32)"
        ]),
        Row("MovedCall", changed: [".Exists(String)", ".Size(String)"]),
        Row("NewOverload", changed: [".Run()"], added: [".Describe(String)"]),
        Row("Numbers", changed: [".MaxBytes()", ".Retries()", ".Share()", ".Timeout()"]),
        Row("Operands", changed: [".Calls()", ".Fields(RefTrace.Diff.Operands+Range)", ".Locals(Int32[])", ".Parameters(Int32,Int32)"]),
        Row("Operators", changed:
        [
            ".Combine(Int32,Int32)", ".Convert(Int64)", ".IsStopped()", ".Overflow(Int32,Int32)", ".Shift(Int32)", ".Stop()", "+Square.Label()"
        ]),
        Row("Overloads", changed: [".Count(System.Collections.Generic.List`1)", ".Half(Int64)", ".Make()"]),
        Row("SameBytes", changed:
        [
            ".CaughtType(String)", ".Field()", ".OtherMethod(Int32,Int32)", ".OwnMethod(Int32)", ".Text()", ".Type(Object)", ".TypeArgument()"
        ]),
        Row("StringSwitch", changed: [".Country(String)"]),
        Row("Texts", changed: [".Greeting(String)", ".Status()"]),
        Row("TypeArguments", changed: [".OfAMethod()", ".OfAParameter()", ".OfARank()", ".OfAType()", ".OfAnArgument()", ".OfAnArray()"]),

        // --- The change stands in code that the compiler put somewhere else ---
        Row("ExtensionMembers", changed: [".Tripled(String)"], added: [".Added(String)"]),
        Row("FirstLambda", changed: [".CountPositive(Int32[])"]),
        Row("InsideAsync", changed:
        [
            ".BecameAsync(System.Threading.Tasks.Task`1)", ".BodyAsync(System.Threading.Tasks.Task`1)",
            ".DeepAsync(System.Threading.Tasks.Task`1,Int32)", ".GenericAsync(System.Threading.Tasks.Task`1)",
            ".LambdaAsync(System.Threading.Tasks.Task`1)"
        ]),
        Row("InsideIterator", changed:
        [
            ".Async(System.Threading.Tasks.Task`1[])", ".Body(Int32)", ".Finally(Int32[])", ".Generic(!!0[])",
            "+Bag`1.System.Collections.Generic.IEnumerable<T>.GetEnumerator()"
        ]),
        Row("InsideLambda", changed:
        [
            ".Async()", ".Capturing(Int32[],Int32)", ".Generic(!!0[])", ".Nested(Int32[][])", ".Plain(Int32[])", "+Box`1.Count()"
        ]),
        Row("InsideLocalFunction", changed:
        [
            ".AsDelegate()", ".Capturing(Int32)", ".Generic(!!0[])", ".Iterator(Int32)", ".Plain(Int32)", ".Recursive(Int32)"
        ]),
        Row("OtherCapture", changed: [".InIterator(Int32[])", ".InLambda(Int32[])"]),
        Row("SwappedLambdas", changed: [".Chain(Int32[])"])
    ];

    private static TestDataRow<(string, string[], string[], string[])> Row(string type,
        string[]? changed = null, string[]? added = null, string[]? removed = null)
        => new((type, changed ?? [], added ?? [], removed ?? [])) { ArgumentsDisplayName = type };

    [TestMethod]
    [DynamicData(nameof(Table))]
    public void Diff_NamesTheMethodsThatReallyChanged(string type, string[] changed, string[] added, string[] removed)
    {
        var report = Diff(Build("Old"), Build("New"));
        Assert.AreEqual(Text(changed, added, removed), Text(Of(type, report.Changed), Of(type, report.Added), Of(type, report.Removed)));
    }

    // No row looks at a method of <PrivateImplementationDetails>, of an anonymous type or of a file-local type.
    [TestMethod]
    public void Diff_NamesNothingOutsideTheTable()
    {
        var report = Diff(Build("Old"), Build("New"));
        string[] named = [.. report.Changed, .. report.Added, .. report.Removed];
        var seen = Table.SelectMany(row => Of(row.Value.Type, named).Select(rest => Namespace + row.Value.Type + rest));
        Assert.AreEqual("", List(named.Except(seen)));
    }

    // The way back takes out what the table adds: the first lambda, a helper of the compiler, a state machine.
    [TestMethod]
    public void Diff_ReadBackwards_SwapsAddedAndRemoved()
    {
        var there = Diff(Build("Old"), Build("New"));
        var back = Diff(Build("New"), Build("Old"));
        Assert.AreEqual(Text(there.Changed, there.Removed, there.Added), Text(back.Changed, back.Added, back.Removed));
    }

    [TestMethod]
    public void Diff_FindsNothingInARebuild()
    {
        Assert.AreNotEqual(AssemblyInspector.Read(Build("Old")).ModuleVersionId, AssemblyInspector.Read(Build("OldAgain")).ModuleVersionId);
        var report = Diff(Build("Old"), Build("OldAgain"));
        Assert.AreEqual(Text([], [], []), Text(report.Changed, report.Added, report.Removed));
    }

    // A row with a misspelled type would find nothing, and pass where nothing is expected.
    [TestMethod]
    public void Table_HasOneRowForEachTypeOfTheFixture()
        => Assert.AreEqual(List(TypesOf("Old").Union(TypesOf("New"))), List(Table.Select(row => row.Value.Type)));

    // The one way to the command. Its report has changedMethods, addedMethods and removedMethods for each assembly.
    private static (string[] Changed, string[] Added, string[] Removed) Diff(string oldPath, string newPath)
    {
        Assert.Inconclusive($"Connect `ref diff {oldPath} {newPath}` here: return changedMethods, addedMethods and removedMethods of its report.");
        return ([], [], []);
    }

    private static string Build(string version)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..",
            "RefTrace.DiffFixture." + version, configuration, "RefTrace.Diff.dll"));
    }

    private static IEnumerable<string> TypesOf(string version)
        => AssemblyInspector.Read(Build(version), Namespace + "*").Types.Select(type => type.Name[Namespace.Length..])
            .Where(name => !name.Contains('+', StringComparison.Ordinal));

    // The methods of a type and of the types inside it, without the type's name.
    private static IEnumerable<string> Of(string type, string[] names)
        => names.Where(name => name.StartsWith(Namespace + type, StringComparison.Ordinal))
            .Select(name => name[(Namespace + type).Length..]).Where(rest => rest is ['.' or '+', ..]);

    private static string Text(IEnumerable<string> changed, IEnumerable<string> added, IEnumerable<string> removed)
        => $"changed: {List(changed)}; added: {List(added)}; removed: {List(removed)}";

    private static string List(IEnumerable<string> names) => string.Join(" ", names.Order(StringComparer.Ordinal));
}
