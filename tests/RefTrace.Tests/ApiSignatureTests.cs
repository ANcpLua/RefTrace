using RefTrace.Core;

namespace RefTrace.Tests;

[TestClass]
public sealed class ApiSignatureTests
{
    private static ApiType Read() => AssemblyInspector.Read(typeof(SignatureFixture<>).Assembly.Location,
        "RefTrace.Tests.SignatureFixture`1").Types.Single();

    [TestMethod]
    public void Read_SignaturesDistinguishOverloadsAndGenericConstraints()
    {
        var type = Read();
        Assert.AreEqual("class", type.Kind);
        CollectionAssert.AreEqual(new[] { "class", "new()" }, type.GenericParameters.Single().Constraints.ToArray());
        var overloads = type.Members.Where(m => m.Name == "Convert").ToArray();
        Assert.HasCount(2, overloads);
        CollectionAssert.AreEquivalent(new[] { "System.Int32", "System.String" }, overloads.Select(m => m.Parameters.Single().Type).ToArray());
        Assert.AreNotEqual(overloads[0].Signature, overloads[1].Signature);
        Assert.IsTrue(overloads.All(m => m.Type == "T"));
        var generic = type.Members.Single(m => m.Name == "Create");
        Assert.AreEqual("TResult", generic.Type);
        Assert.AreEqual("TResult", generic.GenericParameters.Single().Name);
        Assert.Contains("System.IDisposable", generic.GenericParameters.Single().Constraints);
        Assert.Contains("where TResult : System.IDisposable, new()", generic.Signature);
    }

    [TestMethod]
    public void Read_SignaturesPreserveRefKindsOptionalDefaultsAndArrays()
    {
        var method = Read().Members.Single(m => m.Name == "Transform");
        CollectionAssert.AreEqual(new[] { "ref", "out", "in", "value", "value" }, method.Parameters.Select(p => p.Passing).ToArray());
        var parameters = method.Parameters.AsSpan();
        Assert.AreEqual("System.Int32&", parameters[0].Type);
        Assert.AreEqual("System.String&", parameters[1].Type);
        Assert.IsTrue(parameters[3].Optional);
        Assert.AreEqual("42", parameters[3].DefaultValue);
        Assert.AreEqual("\"line\\nquote\\\"\"", parameters[4].DefaultValue);
        Assert.AreEqual("T[]", method.Type);
        Assert.Contains("ref System.Int32 value", method.Signature);
        Assert.Contains("out System.String text", method.Signature);
        Assert.Contains("in System.Int64 input", method.Signature);
    }

    private static ApiType ReadByReferenceFixture(string name) =>
        AssemblyInspector.Read(LanguageMetadataTests.FixturePath(), "RefTrace.LanguageFixture." + name).Types.Single();

    [TestMethod]
    [DataRow("ByReference", "virtual")]
    [DataRow("IByReference", "abstract")]
    public void Read_ModifiedByReferenceParametersRetainPassingAndModifier(string typeName, string memberModifier)
    {
        var method = ReadByReferenceFixture(typeName).Members.Single(m => m.Name == "Inspect");
        const string modifier = " modreq(System.Runtime.InteropServices.InAttribute)";
        var parameters = method.Parameters.AsSpan();
        Assert.AreEqual(new ApiParameter("input", "System.Int32&" + modifier, "in", false, null), parameters[0]);
        Assert.AreEqual(new ApiParameter("location", "System.Int32&" + modifier, "ref readonly", false, null), parameters[1]);
        Assert.AreEqual($"public {memberModifier} System.Void Inspect(in System.Int32{modifier} input, ref readonly System.Int32{modifier} location)", method.Signature);
    }

    [TestMethod]
    public void Read_ReportsOrdinaryRefReadonlyParameter()
    {
        var method = ReadByReferenceFixture("ByReference").Members.Single(m => m.Name == "Read");
        Assert.AreEqual(new ApiParameter("location", "System.Int32&", "ref readonly", false, null), method.Parameters.Single());
        Assert.AreEqual("public static System.Void Read(ref readonly System.Int32 location)", method.Signature);
    }

    [TestMethod]
    public void Read_FunctionPointerReturnAndParameterByReferenceAreIndependent()
    {
        const string pointer = "methodptr[Default]()->System.Int32";
        var overloads = ReadByReferenceFixture("ByReference").Members.Where(m => m.Name == "Callback").ToArray();
        foreach (var overload in overloads) Assert.IsFalse(overload.RequiresUnsafe, overload.Signature);
        CollectionAssert.AreEquivalent(new[]
        {
            (pointer + "&", "value", $"public static System.Void Callback({pointer}& callback)"),
            ("(" + pointer + ")&", "ref", $"public static System.Void Callback(ref {pointer} callback)"),
            ("(" + pointer + "&)&", "ref", $"public static System.Void Callback(ref {pointer}& callback)")
        }, overloads.Select(m => (m.Parameters.Single().Type, m.Parameters.Single().Passing, m.Signature)).ToArray());
    }

    [TestMethod]
    public void Read_FunctionPointerKeepsNestedOptionalModifiersAndOuterRequiredModifier()
    {
        const string pointer = "methodptr[Unmanaged]()->System.Int32& modopt(System.Runtime.CompilerServices.CallConvSuppressGCTransition)"
            + " modopt(System.Runtime.CompilerServices.CallConvCdecl)";
        const string modifier = " modreq(System.Runtime.InteropServices.InAttribute)";
        var method = ReadByReferenceFixture("ByReference").Members.Single(m => m.Name == "Suppressed");
        Assert.AreEqual(new ApiParameter("callback", "(" + pointer + ")&" + modifier, "in", false, null), method.Parameters.Single());
        Assert.AreEqual($"public unsafe virtual System.Void Suppressed(in ({pointer}){modifier} callback)", method.Signature);
    }

    [TestMethod]
    public void Read_ExtensionRetainsRefReadonlyReceiverAndParameter()
    {
        var method = ReadByReferenceFixture("ByReferenceExtensions").Members.Single(m => m.Receiver is not null);
        Assert.AreEqual(new ApiParameter("receiver", "System.Int32&", "ref readonly", false, null), method.Receiver);
        Assert.AreEqual(new ApiParameter("location", "System.Int64&", "ref readonly", false, null), method.Parameters.Single());
        Assert.AreEqual("extension(ref readonly System.Int32 receiver) public System.Int32 ReadLocation(ref readonly System.Int64 location)", method.Signature);
    }

    [TestMethod]
    public void Read_MarksTheReceiverOfAnExtensionMethod()
    {
        var members = AssemblyInspector.Read(typeof(Enumerable).Assembly.Location, "System.Linq.Enumerable").Types.Single().Members;
        Assert.AreEqual("public static System.Collections.Generic.IEnumerable`1<TSource> Append<TSource>(this System.Collections.Generic.IEnumerable`1<TSource> source, TSource element)",
            members.Single(m => m.Name == "Append").Signature);
        Assert.AreEqual("public static System.Collections.Generic.IEnumerable`1<System.Int32> Range(System.Int32 start, System.Int32 count)",
            members.Single(m => m.Name == "Range").Signature);
    }

    [TestMethod]
    public void Read_ReportsConstructorsIndexersEventsFieldsAndAccessorVisibility()
    {
        var members = Read().Members;
        Assert.AreEqual("System.String", members.Single(m => m.Kind == "constructor").Parameters.Single().Type);
        var indexer = members.Single(m => m.Name == "Item");
        Assert.AreEqual("System.Int32", indexer.Parameters.Single().Type);
        CollectionAssert.AreEqual(new[] { "get:public", "set:protected" }, indexer.Accessors.ToArray());
        var property = members.Single(m => m.Name == "Name");
        CollectionAssert.AreEqual(new[] { "get:public", "init:public" }, property.Accessors.ToArray());
        Assert.AreEqual("event", members.Single(m => m.Name == "Changed").Kind);
        Assert.AreEqual("System.EventHandler", members.Single(m => m.Name == "Changed").Type);
        Assert.Contains("const System.Int32 Limit = 7", members.Single(m => m.Name == "Limit").Signature);
        Assert.IsFalse(members.Any(m => m.Name is "Hidden" or "get_Item" or "set_Item" or "add_Changed" or "remove_Changed"));
    }
}

public class SignatureFixture<T> where T : class, new()
{
    static SignatureFixture() => throw new InvalidOperationException("Metadata must never execute this type.");
    public SignatureFixture(string name) => Name = name;
    public T Convert(int value) => throw new NotSupportedException();
    public T Convert(string value) => throw new NotSupportedException();
    public TResult Create<TResult>() where TResult : IDisposable, new() => throw new NotSupportedException();
    public T[] Transform(ref int value, out string text, in long input, int count = 42, string label = "line\nquote\"") => throw new NotSupportedException();
    public string this[int index] { get => throw new NotSupportedException(); protected set => throw new NotSupportedException(); }
    public string Name { get => throw new NotSupportedException(); init => throw new NotSupportedException(); }
    public event EventHandler Changed { add => throw new NotSupportedException(); remove => throw new NotSupportedException(); }
    public const int Limit = 7;
    internal void Hidden() => throw new NotSupportedException();
}
