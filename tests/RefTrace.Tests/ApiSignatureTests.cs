using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RefTrace.Core;
using RefTrace.Metadata;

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
    public void Read_InteropInAndInOutRefParametersRemainRef()
    {
        var method = ReadByReferenceFixture("ByReference").Members.Single(m => m.Name == "InteropRef");
        CollectionAssert.AreEqual(new[] { "ref", "ref" }, method.Parameters.Select(p => p.Passing).ToArray());
        Assert.AreEqual("public static System.Void InteropRef(ref System.Int32 input, ref System.Int32 both)", method.Signature);
    }

    [TestMethod]
    public void Read_DistinguishesRefAndRefReadonlyReturnsOnMethodsAndProperties()
    {
        const string modifier = " modreq(System.Runtime.InteropServices.InAttribute)";
        var type = ReadByReferenceFixture("ByReference");
        var getRef = type.Members.Single(m => m.Name == "GetRef");
        var getRefReadonly = type.Members.Single(m => m.Name == "GetRefReadonly");
        var mutableSlot = type.Members.Single(m => m.Name == "MutableSlot");
        var readOnlySlot = type.Members.Single(m => m.Name == "ReadOnlySlot");

        Assert.AreEqual("System.Int32&", getRef.Type);
        Assert.AreEqual("public static ref System.Int32 GetRef()", getRef.Signature);
        Assert.AreEqual("System.Int32&" + modifier, getRefReadonly.Type);
        Assert.AreEqual($"public static ref readonly System.Int32{modifier} GetRefReadonly()", getRefReadonly.Signature);
        Assert.AreEqual("public static ref System.Int32 MutableSlot { get:public; }", mutableSlot.Signature);
        Assert.AreEqual($"public static ref readonly System.Int32{modifier} ReadOnlySlot {{ get:public; }}", readOnlySlot.Signature);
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

    [TestMethod]
    public void Read_HandlesMalformedClosedDerivedTypesDuplicateParamsModoptInitTypedByRefAndOrphanNested()
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("EdgeFixture.dll"),
            metadata.GetOrAddGuid(new Guid("76b9be21-72b0-4169-a64f-5152f8bc4d3c")), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("EdgeFixture"), new Version(1, 0, 0, 0),
            default, default, 0, AssemblyHashAlgorithm.None);
        var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0),
            default, default, 0, default);
        var objectType = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
        var valueType = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("ValueType"));
        var isClosedAttr = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System.Runtime.CompilerServices"), metadata.GetOrAddString("IsClosedTypeAttribute"));
        var isClosedCtor = metadata.AddMemberReference(isClosedAttr, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(new byte[] { 0x20, 0, 1 }));
        var isExternalInit = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System.Runtime.CompilerServices"), metadata.GetOrAddString("IsExternalInit"));
        var extLayoutAttr = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System.Runtime.InteropServices"), metadata.GetOrAddString("ExtendedLayoutAttribute"));
        var extLayoutKind = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System.Runtime.InteropServices"), metadata.GetOrAddString("ExtendedLayoutKind"));
        var extLayoutCtorSig = new BlobBuilder();
        new BlobEncoder(extLayoutCtorSig).MethodSignature(isInstanceMethod: true).Parameters(1, r => r.Void(), p => p.AddParameter().Type().Type(extLayoutKind, isValueType: true));
        var extLayoutCtor = metadata.AddMemberReference(extLayoutAttr, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(extLayoutCtorSig));

        var firstField = MetadataTokens.FieldDefinitionHandle(1);
        var firstMethod = MetadataTokens.MethodDefinitionHandle(1);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default, firstField, firstMethod);

        // 1. Orphan NestedPublic type (no NestedClass row -> nil declaring type) must not crash.
        metadata.AddTypeDefinition(TypeAttributes.NestedPublic, metadata.GetOrAddString("Edge"), metadata.GetOrAddString("OrphanNested"),
            objectType, firstField, firstMethod);

        // 2. Closed class with a null element in IsClosedTypeAttribute.DerivedTypes, duplicate Param sequence rows,
        //    and a property setter whose return type uses modopt(IsExternalInit) rather than modreq(IsExternalInit).
        var closedType = metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Abstract,
            metadata.GetOrAddString("Edge"), metadata.GetOrAddString("ClosedWithNull"), objectType, firstField, firstMethod);
        var closedBlob = new BlobBuilder();
        closedBlob.WriteUInt16(1); // prolog
        closedBlob.WriteUInt16(1); // 1 named argument
        closedBlob.WriteByte(0x54); // PROPERTY
        closedBlob.WriteByte(0x1d); // SZARRAY
        closedBlob.WriteByte(0x50); // System.Type
        closedBlob.WriteSerializedString("DerivedTypes");
        closedBlob.WriteInt32(2); // length 2: one null, one valid type
        closedBlob.WriteSerializedString(null);
        closedBlob.WriteSerializedString("Edge.ValidChild");
        metadata.AddCustomAttribute(closedType, isClosedCtor, metadata.GetOrAddBlob(closedBlob));

        var param1 = metadata.AddParameter(ParameterAttributes.None, metadata.GetOrAddString("first"), 1);
        metadata.AddParameter(ParameterAttributes.None, metadata.GetOrAddString("dupFirst"), 1); // duplicate sequence number!
        var dupSig = new BlobBuilder();
        new BlobEncoder(dupSig).MethodSignature().Parameters(1, r => r.Void(), p => p.AddParameter().Type().Int32());
        metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
            metadata.GetOrAddString("WithDuplicateParam"), metadata.GetOrAddBlob(dupSig), -1, param1);

        // Setter with modopt(IsExternalInit) must stay "set:public", not "init:public".
        var setterParam = metadata.AddParameter(ParameterAttributes.None, metadata.GetOrAddString("value"), 1);
        var setterSig = new BlobBuilder();
        new BlobEncoder(setterSig).MethodSignature(isInstanceMethod: true).Parameters(1,
            r =>
            {
                r.CustomModifiers().AddModifier(isExternalInit, isOptional: true);
                r.Void();
            },
            p => p.AddParameter().Type().Int32());
        var setterMethod = metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.SpecialName, MethodImplAttributes.IL,
            metadata.GetOrAddString("set_Value"), metadata.GetOrAddBlob(setterSig), -1, setterParam);
        var propSig = new BlobBuilder();
        new BlobEncoder(propSig).PropertySignature(isInstanceProperty: true).Parameters(0, r => r.Type().Int32(), _ => { });
        var prop = metadata.AddProperty(PropertyAttributes.None, metadata.GetOrAddString("Value"), metadata.GetOrAddBlob(propSig));
        metadata.AddPropertyMap(closedType, prop);
        metadata.AddMethodSemantics(prop, MethodSemanticsAttributes.Setter, setterMethod);

        // 3. [ExtendedLayout(CStruct)] struct containing an ELEMENT_TYPE_TYPEDBYREF (0x16) field must be rejected.
        var typedRefField = metadata.AddFieldDefinition(FieldAttributes.Public, metadata.GetOrAddString("Ref"),
            metadata.GetOrAddBlob(new byte[] { 0x06, 0x16 }));
        var typedRefStruct = metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Sealed | (TypeAttributes)0x18,
            metadata.GetOrAddString("Edge"), metadata.GetOrAddString("TypedRefLayout"), valueType, typedRefField, MetadataTokens.MethodDefinitionHandle(3));
        var extBlob = new BlobBuilder();
        extBlob.WriteUInt16(1);
        extBlob.WriteInt32(0); // CStruct
        extBlob.WriteUInt16(0);
        metadata.AddCustomAttribute(typedRefStruct, extLayoutCtor, metadata.GetOrAddBlob(extBlob));

        // 4. Extension grouping type with duplicate marker type names must not throw ArgumentException.
        var extAttr = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System.Runtime.CompilerServices"), metadata.GetOrAddString("ExtensionAttribute"));
        var extCtor = metadata.AddMemberReference(extAttr, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(new byte[] { 0x20, 0, 1 }));
        var host = metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed,
            metadata.GetOrAddString("Edge"), metadata.GetOrAddString("DupMarkers"), objectType, MetadataTokens.FieldDefinitionHandle(2), MetadataTokens.MethodDefinitionHandle(3));
        var grouping = metadata.AddTypeDefinition(TypeAttributes.NestedPublic | TypeAttributes.SpecialName | TypeAttributes.Sealed,
            default, metadata.GetOrAddString("<G>$Dup"), objectType, MetadataTokens.FieldDefinitionHandle(2), MetadataTokens.MethodDefinitionHandle(3));
        metadata.AddNestedType(grouping, host);
        metadata.AddCustomAttribute(grouping, extCtor, metadata.GetOrAddBlob(new byte[] { 1, 0, 0, 0 }));
        var marker1 = metadata.AddTypeDefinition(TypeAttributes.NestedPublic | TypeAttributes.SpecialName | TypeAttributes.Sealed,
            default, metadata.GetOrAddString("<M>$Same"), objectType, MetadataTokens.FieldDefinitionHandle(2), MetadataTokens.MethodDefinitionHandle(3));
        var marker2 = metadata.AddTypeDefinition(TypeAttributes.NestedPublic | TypeAttributes.SpecialName | TypeAttributes.Sealed,
            default, metadata.GetOrAddString("<M>$Same"), objectType, MetadataTokens.FieldDefinitionHandle(2), MetadataTokens.MethodDefinitionHandle(3));
        metadata.AddNestedType(marker1, grouping);
        metadata.AddNestedType(marker2, grouping);

        var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
            new MetadataRootBuilder(metadata), new BlobBuilder(), flags: CorFlags.ILOnly);
        var image = new BlobBuilder();
        pe.Serialize(image);
        using var stream = new MemoryStream(image.ToArray());

        var report = AssemblyInspector.Read(stream, "edge.dll", "*");

        Assert.IsFalse(report.Types.Any(t => t.Name == "Edge.OrphanNested"));
        Assert.IsTrue(report.Types.Any(t => t.Name == "Edge.DupMarkers"));
        var closed = report.Types.Single(t => t.Name == "Edge.ClosedWithNull");
        CollectionAssert.AreEqual(new[] { "Edge.ValidChild" }, closed.ClosedDerivedTypes!.Value.ToArray());
        var dupMethod = closed.Members.Single(m => m.Name == "WithDuplicateParam");
        Assert.AreEqual("first", dupMethod.Parameters.Single().Name);
        var valueProp = closed.Members.Single(m => m.Name == "Value");
        CollectionAssert.AreEqual(new[] { "set:public" }, valueProp.Accessors.ToArray());
        var typedRef = report.Types.Single(t => t.Name == "Edge.TypedRefLayout");
        var note = typedRef.Notes.Single();
        Assert.Contains("TypedReference", note);
        Assert.Contains("TypeLoadException", note);
    }

    [TestMethod]
    public void Read_PreservesGenericParameterVarianceInMetadataAndDeclaration()
    {
        var type = AssemblyInspector.Read(typeof(IVariantPipe<,>).Assembly.Location,
            "RefTrace.Tests.IVariantPipe`2").Types.Single();

        Assert.AreSequenceEqual(["in", "out"], type.GenericParameters.Select(p => p.Variance).ToArray());
        Assert.AreEqual("interface RefTrace.Tests.IVariantPipe`2<in TIn, out TOut>", ApiText.Declaration(type));

        var invariant = Read();
        Assert.IsNull(invariant.GenericParameters.Single().Variance);
        Assert.StartsWith("class RefTrace.Tests.SignatureFixture`1<T>", ApiText.Declaration(invariant));
    }
}

public interface IVariantPipe<in TIn, out TOut>
{
    TOut Map(TIn input);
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
