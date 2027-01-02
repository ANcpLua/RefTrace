using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using RefTrace.Cli;
using RefTrace.Core;
using RefTrace.Metadata;

namespace RefTrace.Tests;

// What `ref diff` has to say about tests/RefTrace.DiffFixture: one row for each type there. The rows say what the C# source
// means and were written before the command ran for the first time. When a row is red, the comment in the type's source
// file says what differs and what makes it hard to see.
//
// A row names a method by what follows the type's name in the report. The spelling is that of `ref shapes`: names from
// metadata, <1>: in front of the parameters of a method with one type parameter, and !!0 for that parameter. A lambda, a
// local function, an iterator and an async method count for the method a person wrote.
[TestClass]
public sealed class DiffTruthTableTests
{
    private const string Namespace = "RefTrace.Diff.";

    public static IEnumerable<TestDataRow<(string Type, string[] Changed, string[] Added, string[] Removed)>> Table { get; } =
    [
        // --- Nothing changed ---
        Row("Attributes"),
        Row("AttributesInTables"),
        Row("BaseTypes"),
        Row("CallerPath"),
        Row("FileLocal"),
        Row("FileLocalTwin"),
        Row("FileLocalEffect"),
        Row("FromAGenerator"),
        Row("HiddenConstants"),
        Row("MovedMembers"),
        Row("RenamedLocals"),
        Row("StructFields"),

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
        Row("ShiftedStateMachines", changed: [".WaitAsync(System.Threading.Tasks.Task`1<Int32>)"],
            added: [".AddedAsync(System.Threading.Tasks.Task`1<Int32>)", ".AddedItems(Int32)"]),

        // --- One thing differs in each of these methods, and it counts ---
        Row("Accessors", changed:
        [
            ".get_Level()", ".get_Limit()", "+Money.op_Addition(RefTrace.Diff.Accessors+Money,RefTrace.Diff.Accessors+Money)"
        ]),
        Row("AnonymousTypes", changed: [".Answer(Int32)"]),
        Row("ArrayContents", changed: [".Mark()", ".Steps()", ".Weights()"]),
        Row("BesideTheInstructions", changed: [".Locked()", ".ProcessId()", ".Uncleared(Int32)"]),
        Row("BesideTheLine", changed: [".Limit(Int32)", ".Text()"]),
        Row("CalledOverload", changed: [".Append(System.Text.StringBuilder)", ".Cut(System.Decimal)", ".Name(String)"]),
        Row("CallerLine", changed: [".Reworded()"]),
        Row("Callers", changed: [".Price(Int32)"]),
        Row("CatchBlocks", changed:
        [
            ".AddedFilter(String)", ".CaughtType(String)", ".Covered(String,String)", ".Filter(String)", ".Order(String)", ".Traded(String)"
        ]),
        Row("Comparison", changed: [".IsBefore(Int32,Int32)", ".IsWithin(Int32,Int32)", ".SumTo(Int32)"]),
        Row("Constants", changed: [".IsFull(Int32)", ".IsUrgent(RefTrace.Diff.Constants+Level)"]),
        Row("Conversions", changed: ["+Money.op_Explicit(RefTrace.Diff.Conversions+Money) -> Int64"],
            added: ["+Money.op_Explicit(RefTrace.Diff.Conversions+Money) -> Double"]),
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
        Row("Overloads", changed: [".Count(System.Collections.Generic.List`1<String>)", ".Half(Int64)", ".Make()"]),
        Row("Overrides", changed: ["+Circle.Name()"]),
        Row("SameBytes", changed:
        [
            ".CaughtType(String)", ".Field()", ".OtherMethod(Int32,Int32)", ".OwnMethod(Int32)", ".Text()", ".Type(Object)", ".TypeArgument()"
        ]),
        Row("StringSwitch", changed: [".Country(String)"]),
        Row("Texts", changed: [".Greeting(String)", ".Status()"]),
        Row("TypeArguments", changed: [".OfAMethod()", ".OfAParameter(<2>:)", ".OfARank()", ".OfAType()", ".OfAnArgument()", ".OfAnArray()"]),

        // --- The change stands in code that the compiler put somewhere else ---
        Row("ExtensionMembers", changed: [".Tripled(String)"], added: [".Added(String)"]),
        Row("FirstLambda", changed: [".CountPositive(Int32[])"]),
        Row("HandedOut", changed: [".Rows(Int32[])"]),
        Row("ImportedInside", changed: [".ProcessId()"]),
        Row("InsideAsync", changed:
        [
            ".BecameAsync(System.Threading.Tasks.Task`1<Int32>)", ".BodyAsync(System.Threading.Tasks.Task`1<Int32>)",
            ".DeepAsync(System.Threading.Tasks.Task`1<Int32[]>,Int32)", ".GenericAsync(<1>:System.Threading.Tasks.Task`1<!!0[]>)",
            ".LambdaAsync(System.Threading.Tasks.Task`1<Int32[]>)"
        ]),
        Row("InsideIterator", changed:
        [
            ".Async(System.Threading.Tasks.Task`1<Int32>[])", ".Body(Int32)", ".Finally(Int32[])", ".Generic(<1>:!!0[])",
            "+Bag`1.System.Collections.Generic.IEnumerable<T>.GetEnumerator()"
        ]),
        Row("InsideLambda", changed:
        [
            ".Async()", ".Capturing(Int32[],Int32)", ".Generic(<1>:!!0[])", ".Nested(Int32[][])", ".Plain(Int32[])", "+Box`1.Count()"
        ]),
        Row("InsideLocalFunction", changed:
        [
            ".AsDelegate()", ".Capturing(Int32)", ".Generic(<1>:!!0[])", ".Iterator(Int32)", ".Plain(Int32)", ".Recursive(Int32)"
        ]),
        Row("InstanceMembers", changed: ["+Cached.Shared(Int32[])"], added: ["+Cached.SaveAsync()", "+Cached.Sum(Int32[])"]),
        Row("OtherCapture", changed: [".InIterator(Int32[])", ".InLambda(Int32[])"]),
        Row("OtherLocalFunction", changed: [".IsEven(Int32)", ".Run(Int32)"]),
        Row("SwappedLambdas", changed: [".Chain(Int32[])"]),

        // --- Named although nothing changed: docs/REFERENCE.md says so ---
        Row("UnseenNames", changed: [".Product(Int32)", ".Rest(Int32[],Int32)"])
    ];

    private static TestDataRow<(string, string[], string[], string[])> Row(string type,
        string[]? changed = null, string[]? added = null, string[]? removed = null)
        => new((type, changed ?? [], added ?? [], removed ?? [])) { ArgumentsDisplayName = type };

    private static readonly DiffReport s_there = DiffInspector.CompareAssemblies(Build("Old"), Build("New"));

    private static DiffAssemblyResult There => s_there.Assemblies.Single();

    [TestMethod]
    [DynamicData(nameof(Table))]
    public void Diff_NamesTheMethodsThatReallyChanged(string type, string[] changed, string[] added, string[] removed)
        => Assert.AreEqual(Text(changed, added, removed),
            Text(Of(type, There.ChangedMethods), Of(type, There.AddedMethods), Of(type, There.RemovedMethods)));

    // No row looks at a method of <PrivateImplementationDetails>, of an anonymous type or of a file-local type. Of those
    // only the one that FileLocalEffect.cs changes has a line.
    [TestMethod]
    public void Diff_NamesNothingOutsideTheTable()
    {
        string[] named = [.. There.ChangedMethods, .. There.AddedMethods, .. There.RemovedMethods];
        var seen = Table.SelectMany(row => Of(row.Value.Type, named).Select(rest => Namespace + row.Value.Type + rest));
        Assert.AreEqual("RefTrace.Diff.<FileLocalEffect>F__Source.Text(String)", List(named.Except(seen)));
    }

    // What an attribute says changes no instruction. The types Attributes and AttributesInTables say what differs.
    [TestMethod]
    public void Diff_NamesTheAttributesThatSaySomethingElse()
        => Assert.AreSequenceEqual(
        [
            "added assembly RefTrace.Diff: none, now [System.CLSCompliant(False)]",
            "added method RefTrace.Diff.Attributes.Came(): none, now [System.ComponentModel.EditorBrowsable(1)]",
            "added method RefTrace.Diff.BesideTheInstructions.Locked(): none, now [MethodImpl(Synchronized)]",
            "added method RefTrace.Diff.BesideTheInstructions.Uncleared(Int32): none, now [System.Runtime.CompilerServices.SkipLocalsInit]",
            "changed field RefTrace.Diff.AttributesInTables+Placed.Value: [FieldOffset(4)], now [FieldOffset(8)]",
            "changed method RefTrace.Diff.Attributes.OtherValue(): [System.ComponentModel.Description(\"one\")], now [System.ComponentModel.Description(\"two\")]",
            "changed parameter RefTrace.Diff.AttributesInTables.Absolute(Boolean) value: [MarshalAs(Bool)], now [MarshalAs(I1)]",
            "changed type RefTrace.Diff.AttributesInTables+Packed: [StructLayout(Sequential, Pack = 1)], now [StructLayout(Sequential, Pack = 4)]",
            "removed assembly RefTrace.Diff: [System.Runtime.CompilerServices.InternalsVisibleTo(\"RefTrace.Diff.Friend\")], now none",
            "removed method RefTrace.Diff.Attributes.Gone(): [System.ComponentModel.Description(\"gone\")], now none",
            "removed type RefTrace.Diff.AttributesInTables+Stored: [Serializable], now none",
            "removed type parameter RefTrace.Diff.AttributesInTables.NameOf(<1>:) T: [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(1)], now none"
        ], There.AttributeChanges.Select(c => $"{c.Change} {c.Kind} {c.Name}: {c.Before ?? "none"}, now {c.After ?? "none"}").Order(StringComparer.Ordinal));

    // What no method and no line of the API says.
    [TestMethod]
    public void Diff_NamesHiddenBaseTypesConstantsAndFieldOrder()
        => Assert.AreSequenceEqual(
        [
            "added constant RefTrace.Diff.HiddenConstants+Step.Third: 3",
            "changed constant RefTrace.Diff.HiddenConstants+Step.Second: 1, now 2",
            "changed constant RefTrace.Diff.Initializers.Factor: 2, now 3",
            "changed constant RefTrace.Diff.InsideAsync.Factor: 2, now 3",
            "changed constant RefTrace.Diff.InsideIterator.Factor: 2, now 3",
            "changed constant RefTrace.Diff.InsideLambda.Factor: 2, now 3",
            "changed constant RefTrace.Diff.InsideLocalFunction.Factor: 2, now 3",
            "changed struct RefTrace.Diff.StructFields+Pair: Int32 First, Int32 Second, now Int32 Second, Int32 First",
            "changed struct RefTrace.Diff.StructFields+Word: Int32 Value, now Single Value",
            "changed type RefTrace.Diff.BaseTypes+Visitor: System.Object, RefTrace.Diff.BaseTypes+IGuest, now System.Object",
            "changed type RefTrace.Diff.BaseTypes+Voice: RefTrace.Diff.BaseTypes+Quiet, now RefTrace.Diff.BaseTypes+Loud"
        ], There.TypeChanges.Select(c => $"{c.Change} {c.Kind} {c.Name}: {string.Join(", now ", new[] { c.Before, c.After }.OfType<string>())}").Order(StringComparer.Ordinal));

    // Embedded.txt has as many bytes as before, and Texts.resources is made of a .resx.
    [TestMethod]
    public void Diff_NamesAnotherEmbeddedFileAndTheTextsOfAResx()
        => Assert.AreSequenceEqual(
        [
            "added Texts.resources/Added: \"new\"", "changed Embedded.txt: 4 bytes, now 4 bytes",
            "changed Texts.resources/Greeting: \"Hello\", now \"Good\\nevening\"", "removed Texts.resources/Gone: \"bye\""
        ], There.ResourceChanges.Select(c => $"{c.Change} {c.Name}: {string.Join(", now ", new[] { c.Before, c.After }.OfType<string>().Select(static text => text.Split(", sha256")[0]))}").Order(StringComparer.Ordinal));

    [TestMethod]
    public void Diff_CountsWhatAGeneratorWroteInANote()
    {
        Assert.Contains("Not listed: 1 changed method(s) in types that a source generator wrote.", s_there.Notes);
        Assert.DoesNotContain(Namespace + "FromAGenerator", There.EffectChanges.Select(change => change.Type));
    }

    // The way back takes out what the table adds: the first lambda, a helper of the compiler, a state machine.
    [TestMethod]
    public void Diff_ReadBackwards_SwapsAddedAndRemoved()
    {
        var back = DiffInspector.CompareAssemblies(Build("New"), Build("Old")).Assemblies.Single();
        Assert.AreEqual(Text(There.ChangedMethods, There.RemovedMethods, There.AddedMethods), Text(back.ChangedMethods, back.AddedMethods, back.RemovedMethods));
    }

    [TestMethod]
    public void Diff_FindsNothingInARebuild()
    {
        var report = DiffInspector.CompareAssemblies(Build("Old"), Build("OldAgain"));
        Assert.AreNotEqual(report.Before.Mvid, report.After.Mvid);
        Assert.IsTrue(report.IsEmpty, DiffText.Render(report));
    }

    // SameBytes is a trap for whoever takes equal bytes for equal methods, and only as long as they are equal. Set and Both
    // are its other half: the same methods with other bytes.
    [TestMethod]
    public void SameBytes_HasTheSameBytesInBothBuilds()
    {
        Assert.AreEqual(BytesOf("Old", static name => name is not ("Set" or "Both")), BytesOf("New", static name => name is not ("Set" or "Both")));
        Assert.AreNotEqual(BytesOf("Old", static name => name is "Set" or "Both"), BytesOf("New", static name => name is "Set" or "Both"));
    }

    private static string BytesOf(string version, Func<string, bool> isAskedFor)
    {
        using var pe = new PEReader(File.OpenRead(Build(version)));
        var reader = pe.GetMetadataReader();
        var type = reader.TypeDefinitions.Select(reader.GetTypeDefinition).Single(type => reader.GetString(type.Name) == "SameBytes");
        return List(type.GetMethods().Select(reader.GetMethodDefinition).Where(method => isAskedFor(reader.GetString(method.Name)))
            .Select(method => $"{reader.GetString(method.Name)} {Convert.ToHexString(pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!)}"));
    }

    // A row with a misspelled type would find nothing, and pass where nothing is expected.
    [TestMethod]
    public void Table_HasOneRowForEachTypeOfTheFixture()
        => Assert.AreEqual(List(TypesOf("Old").Union(TypesOf("New"))), List(Table.Select(row => row.Value.Type)));

    internal static string Build(string version)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..",
            "RefTrace.DiffFixture." + version, configuration, "RefTrace.Diff.dll"));
    }

    private static IEnumerable<string> TypesOf(string version)
        => AssemblyInspector.Read(Build(version), Namespace + "*").Types.Select(type => type.Name[Namespace.Length..])
            .Where(name => !name.Contains('+', StringComparison.Ordinal));

    // The methods of a type and of the types inside it, without the type's name.
    private static IEnumerable<string> Of(string type, IEnumerable<string> names)
        => names.Where(name => name.StartsWith(Namespace + type, StringComparison.Ordinal))
            .Select(name => name[(Namespace + type).Length..]).Where(rest => rest is ['.' or '+', ..]);

    private static string Text(IEnumerable<string> changed, IEnumerable<string> added, IEnumerable<string> removed)
        => $"changed: {List(changed)}; added: {List(added)}; removed: {List(removed)}";

    private static string List(IEnumerable<string> names) => string.Join(" ", names.Order(StringComparer.Ordinal));
}
