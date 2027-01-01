using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using RefTrace.Metadata;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace RefTrace.Tests;

[TestClass]
public sealed class ReflectionInspectorTests(TestContext context)
{
    [TestMethod]
    public void Read_FindsCallsWithCallerOffsetCategoryAndAssembly()
    {
        var report = ReflectionInspector.Read(typeof(ReflectionSamples).Assembly.Location);
        var discovery = report.Findings.Single(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.Discover)}", StringComparison.Ordinal));
        Assert.AreEqual("System.Type", discovery.TargetType);
        Assert.AreEqual("GetType", discovery.TargetMember);
        Assert.AreEqual("reflection-discovery", discovery.Category);
        Assert.AreEqual("System.Runtime", discovery.TargetAssembly);
        Assert.IsGreaterThanOrEqualTo(0, discovery.IlOffset);
        Assert.StartsWith("0x06", discovery.CallerToken);
        Assert.IsTrue(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.Load)}", StringComparison.Ordinal)
            && f is { TargetType: "System.Runtime.Loader.AssemblyLoadContext", Category: "assembly-loading" }));
    }

    [TestMethod]
    public void Read_HandlesGenericMethodsAndGenericDeclaringTypes()
    {
        var report = ReflectionInspector.Read(typeof(ReflectionSamples).Assembly.Location);
        Assert.IsTrue(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.Activate)}", StringComparison.Ordinal)
            && f.TargetMember == "CreateInstance"));
        Assert.IsTrue(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.CompileExpression)}", StringComparison.Ordinal)
            && f.Category == "expression-compilation"));
    }

    [TestMethod]
    public void Read_TypeofAndLiteralNames_AreNotReflectionFindings()
    {
        var report = ReflectionInspector.Read(typeof(ReflectionSamples).Assembly.Location);
        Assert.IsFalse(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.Harmless)}", StringComparison.Ordinal)));
        Assert.IsFalse(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.Literal)}", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Read_ConstantOperandContainingCallByte_IsNotAnInstruction()
    {
        var il = new BlobBuilder();
        il.WriteByte((byte)ILOpCode.Ldc_i4);
        il.WriteInt32(0x28); // A call byte inside an integer operand is not an instruction.
        il.WriteByte((byte)ILOpCode.Pop);
        il.WriteByte((byte)ILOpCode.Ret);
        using var image = SafetyPe.Create(il.ToArray());
        var report = ReflectionInspector.Read(image, "constant.dll");
        Assert.AreEqual(1, report.MethodBodiesScanned);
        Assert.IsEmpty(report.Findings);
    }

    [TestMethod]
    [DataRow("netstandard", 1)]
    [DataRow("System.Runtime", 1)]
    [DataRow("Custom.ReflectionLike.Library", 0)]
    public void Read_RecognizesFrameworkFacadesWithoutMatchingArbitraryLibraries(string scope, int expected)
    {
        using var image = SafetyPe.Create([], reflectionScope: scope);
        var report = ReflectionInspector.Read(image, "facade.dll");
        Assert.HasCount(expected, report.Findings);
        if (expected != 0) Assert.AreEqual(scope, report.Findings[0].TargetAssembly);
    }

    [TestMethod]
    public void Read_OperandBoundariesMatchCliOpcodeDefinitions()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode opcode || opcode.OperandType == OperandType.InlineMethod) continue;
            var value = unchecked((ushort)opcode.Value);
            if (!Enum.IsDefined((ILOpCode)value)) continue;
            var bytes = new List<byte>();
            if (opcode.Size == 2) bytes.Add(0xfe);
            bytes.Add((byte)value);
            var length = opcode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 12,
                _ => 4
            };
            bytes.AddRange(opcode.OperandType == OperandType.InlineSwitch
                ? [2, 0, 0, 0, 0x28, 0, 0, 0, 0x28, 0, 0, 0]
                : Enumerable.Repeat((byte)0x28, length));
            // Type.GetType stands right behind the operand: a byte too few finds a call inside it, a byte too many misses this one.
            bytes.AddRange([0x28, 1, 0, 0, 0x0a, 0x26, 0x2a]);
            using var image = SafetyPe.Create(bytes.ToArray(), reflectionScope: "System.Runtime");
            var report = ReflectionInspector.Read(image, "operand.dll");
            Assert.AreEqual("GetType", string.Join(", ", report.Findings.Select(f => f.TargetMember)), $"The operand of {opcode.Name} was not read with its own length.");
        }
    }

    [TestMethod]
    [DataRow(new byte[] { 0x28 })]
    [DataRow(new byte[] { 0xfe })]
    [DataRow(new byte[] { 0x45, 0xff, 0xff, 0xff, 0x7f })]
    public void Read_TruncatedIl_IsRejected(byte[] il)
    {
        Assert.ThrowsExactly<BadImageFormatException>(() =>
        {
            using var image = SafetyPe.Create(il);
            ReflectionInspector.Read(image, "bad-il.dll");
        });
    }

    [TestMethod]
    public void Read_NonIlMethodWithNonZeroRva_IsSkippedWithoutThrowing()
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("NativeMethod.dll"),
            metadata.GetOrAddGuid(new Guid("5a2e3e91-d84a-40e0-96de-8f4d0e61c001")), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("NativeMethod"), new Version(1, 0, 0, 0),
            default, default, 0, AssemblyHashAlgorithm.None);
        var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(10, 0, 0, 0),
            default, default, 0, default);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var objectType = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
        metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Fixture"), metadata.GetOrAddString("Mixed"),
            objectType, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

        var bodies = new BlobBuilder();
        // Put invalid IL header bytes at offset 0 so a non-IL method pointing there would crash GetMethodBody if scanned.
        bodies.WriteBytes(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });
        var il = new InstructionEncoder(new BlobBuilder());
        il.OpCode(ILOpCode.Ret);
        var ilOffset = new MethodBodyStreamEncoder(bodies).AddMethodBody(il);
        var sig = metadata.GetOrAddBlob(new byte[] { 0, 0, 1 });
        metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.Native,
            metadata.GetOrAddString("NativeStub"), sig, -1, MetadataTokens.ParameterHandle(1));
        metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.Native,
            metadata.GetOrAddString("NativeWithRva"), sig, 0, MetadataTokens.ParameterHandle(1));
        metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
            metadata.GetOrAddString("Managed"), sig, ilOffset, MetadataTokens.ParameterHandle(1));

        var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
            new MetadataRootBuilder(metadata), bodies, flags: 0);
        var output = new BlobBuilder();
        pe.Serialize(output);
        using var stream = new MemoryStream(output.ToArray());

        var report = ReflectionInspector.Read(stream, "native-method.dll");
        Assert.AreEqual(1, report.MethodBodiesScanned);
        Assert.IsEmpty(report.Findings);
    }

    [TestMethod]
    public void Read_ExpandedCatalog_DetectsDelegateIlGenerationAssemblyTypeActivationAndIteratorFinally()
    {
        var report = ReflectionInspector.Read(typeof(ReflectionSamples).Assembly.Location);

        Assert.IsTrue(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.BindDelegate)}", StringComparison.Ordinal)
            && f is { TargetType: "System.Delegate", TargetMember: "CreateDelegate", Category: "reflection-invocation" }));
        Assert.IsTrue(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.EmitRet)}", StringComparison.Ordinal)
            && f is { TargetAssembly: "System.Reflection.Emit.ILGeneration", TargetType: "System.Reflection.Emit.ILGenerator", Category: "dynamic-code" }));
        Assert.IsTrue(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.ActivateFromAssembly)}", StringComparison.Ordinal)
            && f is { TargetType: "System.Reflection.Assembly", TargetMember: "CreateInstance", Category: "reflection-activation" }));
        Assert.IsTrue(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.InspectAssemblyTypes)}", StringComparison.Ordinal)
            && f is { TargetType: "System.Reflection.Assembly", TargetMember: "GetForwardedTypes", Category: "reflection-discovery" }));
        Assert.IsTrue(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.InspectAssemblyTypes)}", StringComparison.Ordinal)
            && f is { TargetType: "System.Reflection.Assembly", TargetMember: "get_DefinedTypes", Category: "reflection-discovery" }));
        Assert.IsTrue(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.InspectTypeMembers)}", StringComparison.Ordinal)
            && f is { TargetType: "System.Type", TargetMember: "GetEvents", Category: "reflection-discovery" }));
        Assert.IsTrue(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.InspectTypeMembers)}", StringComparison.Ordinal)
            && f is { TargetType: "System.Type", TargetMember: "GetNestedTypes", Category: "reflection-discovery" }));
        Assert.IsTrue(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.InspectTypeMembers)}", StringComparison.Ordinal)
            && f is { TargetType: "System.Type", TargetMember: "MakeArrayType", Category: "reflection-discovery" }));
        Assert.IsTrue(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.AllocateUninitialized)}", StringComparison.Ordinal)
            && f is { TargetType: "System.Runtime.CompilerServices.RuntimeHelpers", TargetMember: "GetUninitializedObject", Category: "reflection-activation" }));
        Assert.IsTrue(report.Findings.Any(f => f.Caller.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.ReadFieldDirect)}", StringComparison.Ordinal)
            && f is { TargetType: "System.Reflection.FieldInfo", TargetMember: "GetValueDirect", Category: "reflection-invocation" }));

        var finallyHit = report.Findings.Single(f =>
            f.DeclaredMethod == $"{typeof(ReflectionSamples).FullName}.{nameof(ReflectionSamples.IteratorWithFinally)}");
        Assert.Contains("<>m__Finally", finallyHit.Caller, StringComparison.Ordinal);
        Assert.AreEqual("GetType", finallyHit.TargetMember);
        Assert.IsNotNull(finallyHit.DeclaredMethodToken);
    }

    [TestMethod]
    [DataRow("mscorlib", "System.Reflection", "Assembly", "ReflectionOnlyLoad", "assembly-loading")]
    [DataRow("System.Runtime.Serialization.Formatters", "System.Runtime.Serialization", "FormatterServices", "GetUninitializedObject", "reflection-activation")]
    [DataRow("System.Reflection.TypeExtensions", "System.Reflection", "TypeExtensions", "GetMethods", "reflection-discovery")]
    [DataRow("System.Runtime", "System", "Delegate", "DynamicInvoke", "reflection-invocation")]
    public void Read_RecognizesLegacyFormatterTypeExtensionsAndDynamicInvokeCalls(
        string scope, string ns, string typeName, string memberName, string expectedCategory)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("CatalogFixture.dll"),
            metadata.GetOrAddGuid(new Guid("6b3f0f80-9a14-432b-b4f2-8c80c4a0d511")), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("CatalogFixture"), new Version(1, 0, 0, 0),
            default, default, 0, AssemblyHashAlgorithm.None);
        var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(10, 0, 0, 0),
            default, default, 0, default);
        var targetScope = scope == "System.Runtime" ? runtime
            : metadata.AddAssemblyReference(metadata.GetOrAddString(scope), new Version(10, 0, 0, 0), default, default, 0, default);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var objectType = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
        metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Fixture"), metadata.GetOrAddString("Caller"),
            objectType, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var targetType = metadata.AddTypeReference(targetScope, metadata.GetOrAddString(ns), metadata.GetOrAddString(typeName));
        var member = metadata.AddMemberReference(targetType, metadata.GetOrAddString(memberName), metadata.GetOrAddBlob(new byte[] { 0, 0, 1 }));

        var code = new BlobBuilder();
        code.WriteByte((byte)ILOpCode.Call);
        code.WriteInt32(MetadataTokens.GetToken(member));
        code.WriteByte((byte)ILOpCode.Ret);
        var bodies = new BlobBuilder();
        var il = new InstructionEncoder(new BlobBuilder());
        il.CodeBuilder.WriteBytes(code.ToArray());
        var offset = new MethodBodyStreamEncoder(bodies).AddMethodBody(il);
        metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
            metadata.GetOrAddString("Invoke"), metadata.GetOrAddBlob(new byte[] { 0, 0, 1 }), offset, MetadataTokens.ParameterHandle(1));

        var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
            new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly);
        var output = new BlobBuilder();
        pe.Serialize(output);
        using var stream = new MemoryStream(output.ToArray());

        var finding = ReflectionInspector.Read(stream, "catalog.dll").Findings.Single();
        Assert.AreEqual(expectedCategory, finding.Category);
        Assert.AreEqual(memberName, finding.TargetMember);
    }

    [TestMethod]
    public async Task Reflection_CountsWhatASourceGeneratorWroteAndListsTheRest()
    {
        var assembly = typeof(GeneratedReflectionSample).Assembly.Location;

        var findings = ReflectionInspector.Read(assembly).Findings.ToLookup(finding => finding.Caller.Split('.')[^2]);
        var text = await Fixtures.RunCliAsync(context, "reflection", assembly, "--plain");

        Assert.IsTrue(findings[nameof(GeneratedReflectionSample)].Single().IsGenerated);
        Assert.IsFalse(findings[nameof(ReflectionSamples)].Any(finding => finding.IsGenerated));
        Assert.DoesNotContain(nameof(GeneratedReflectionSample), text.Output);
        Assert.Contains(nameof(ReflectionSamples), text.Output);
    }

    [TestMethod]
    [DataRow("System.Runtime", "LoadWithPartialName")]
    [DataRow("mscorlib", "LoadWithPartialName")]
    [DataRow("System.Runtime", "LoadModule")]
    public void Read_DetectsAssemblyLoadWithPartialNameAndLoadModule(string scope, string memberName)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("LoadLegacyFixture.dll"),
            metadata.GetOrAddGuid(new Guid("7a4e0f80-9a14-432b-b4f2-8c80c4a0d512")), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("LoadLegacyFixture"), new Version(1, 0, 0, 0),
            default, default, 0, AssemblyHashAlgorithm.None);
        var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0),
            default, default, 0, default);
        var targetScope = scope == "System.Runtime" ? runtime
            : metadata.AddAssemblyReference(metadata.GetOrAddString(scope), new Version(4, 0, 0, 0), default, default, 0, default);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var objectType = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
        metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Fixture"), metadata.GetOrAddString("Caller"),
            objectType, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var targetType = metadata.AddTypeReference(targetScope, metadata.GetOrAddString("System.Reflection"), metadata.GetOrAddString("Assembly"));
        var member = metadata.AddMemberReference(targetType, metadata.GetOrAddString(memberName), metadata.GetOrAddBlob(new byte[] { 0, 0, 1 }));

        var il = new InstructionEncoder(new BlobBuilder());
        il.Call(member);
        il.OpCode(ILOpCode.Ret);
        var bodies = new BlobBuilder();
        var offset = new MethodBodyStreamEncoder(bodies).AddMethodBody(il);
        metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
            metadata.GetOrAddString("Invoke"), metadata.GetOrAddBlob(new byte[] { 0, 0, 1 }), offset, MetadataTokens.ParameterHandle(1));

        var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
            new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly);
        var output = new BlobBuilder();
        pe.Serialize(output);
        using var stream = new MemoryStream(output.ToArray());

        var finding = Assert.ContainsSingle(ReflectionInspector.Read(stream, "load-legacy.dll").Findings);
        Assert.AreEqual("assembly-loading", finding.Category);
        Assert.AreEqual("System.Reflection.Assembly", finding.TargetType);
        Assert.AreEqual(memberName, finding.TargetMember);
    }
}

// The JSON source generator writes such lookups by the hundred.
[System.CodeDom.Compiler.GeneratedCode("RefTrace.Tests", "1.0.0")]
public static class GeneratedReflectionSample
{
    public static PropertyInfo? Find() => typeof(string).GetProperty("Length");
}

// These methods are read as IL fixtures; invoking them would invalidate the tests.
public static class ReflectionSamples
{
    static ReflectionSamples() => throw new InvalidOperationException("Metadata inspection must not execute this type.");
    public static Type? Discover(string name) => Type.GetType(name);
    public static T Activate<T>() => Activator.CreateInstance<T>();
    public static Assembly Load(string path) => AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
    public static Func<int> CompileExpression() => Expression.Lambda<Func<int>>(Expression.Constant(1)).Compile();
    public static Delegate BindDelegate(Type delegateType, MethodInfo method) => Delegate.CreateDelegate(delegateType, method);
    public static void EmitRet(ILGenerator il) => il.Emit(OpCodes.Ret);
    public static object? ActivateFromAssembly(Assembly assembly, string name) => assembly.CreateInstance(name);
    public static (Type[], IEnumerable<TypeInfo>) InspectAssemblyTypes(Assembly assembly) => (assembly.GetForwardedTypes(), assembly.DefinedTypes);
    public static (EventInfo[], Type[], Type) InspectTypeMembers(Type type) => (type.GetEvents(), type.GetNestedTypes(), type.MakeArrayType());
    public static object AllocateUninitialized(Type type) => RuntimeHelpers.GetUninitializedObject(type);
    public static object? ReadFieldDirect(FieldInfo field, TypedReference target) => field.GetValueDirect(target);
    public static IEnumerable<int> IteratorWithFinally(string name)
    {
        try
        {
            yield return 1;
        }
        finally
        {
            _ = Type.GetType(name);
        }
    }
    public static Type Harmless() => typeof(ReflectionSamples);
    public static string Literal() => "System.Reflection.Assembly.Load";
    [RequiresDynamicCode("A fixture requiring runtime code generation.")]
    public static void DynamicContract() { }
    [RequiresUnreferencedCode("A fixture requiring preserved metadata.")]
    public static void TrimmingContract() { }
}
