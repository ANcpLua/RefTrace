using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RefTrace.Metadata;
using RefTrace.Core;

namespace RefTrace.Tests;

[TestClass]
public sealed class AotInspectorTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Read_DeclaredCompatibility_IsNotAProof(bool declared)
    {
        using var image = SafetyPe.Create([0x2a], declared);
        var report = AotInspector.Read(image, "claim.dll");
        Assert.AreEqual(declared, report.DeclaredAotCompatible);
        Assert.AreEqual("not-established", report.Assessment);
        Assert.AreEqual("managed-il", report.ManagedCodeFormat);
        Assert.IsEmpty(report.Reflection.Findings);
    }

    [TestMethod]
    public void Read_RequiresAnnotations_PreservesContractAndMessage()
    {
        var report = AotInspector.Read(typeof(ReflectionSamples).Assembly.Location);
        var dynamic = report.Annotations.Single(a => a.Owner.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.DynamicContract)}", StringComparison.Ordinal));
        Assert.AreEqual("System.Diagnostics.CodeAnalysis.RequiresDynamicCodeAttribute", dynamic.Attribute);
        Assert.AreEqual("A fixture requiring runtime code generation.", dynamic.Arguments.Single());
        Assert.IsTrue(report.Annotations.Any(a => a.Owner.EndsWith($"{nameof(ReflectionSamples)}.{nameof(ReflectionSamples.TrimmingContract)}", StringComparison.Ordinal)
            && a.Attribute.EndsWith("RequiresUnreferencedCodeAttribute", StringComparison.Ordinal)));
        Assert.IsNull(report.DeclaredAotCompatible);
    }

    [TestMethod]
    public void Read_MalformedManagedNativeHeaderDirectory_DoesNotThrowArgumentOutOfRange()
    {
        using var baseline = SafetyPe.Create([0x2a]);
        var bytes = baseline.ToArray();
        int corOffset;
        using (var probe = new PEReader(new MemoryStream(bytes, writable: false)))
            corOffset = probe.PEHeaders.CorHeaderStartOffset;
        // IMAGE_COR20_HEADER.ManagedNativeHeaderDirectory sits at offset +64 (RVA) and +68 (Size).
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(corOffset + 64, 4), 0x7FFF0000);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(corOffset + 68, 4), 16);

        using var patched = new MemoryStream(bytes, writable: false);
        var report = AotInspector.Read(patched, "bad-native-header.dll");
        Assert.AreEqual("managed-native-header", report.ManagedCodeFormat);
    }

    [TestMethod]
    public void Read_MixedModeWithoutILOnlyFlag_ReportsMixedMode()
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("Mixed.dll"),
            metadata.GetOrAddGuid(new Guid("92e4e4d6-f6f3-4d4a-a6d2-5a3a9d63f112")), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("Mixed"), new Version(1, 0, 0, 0),
            default, default, 0, AssemblyHashAlgorithm.None);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"),
            default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
            new MetadataRootBuilder(metadata), new BlobBuilder(), flags: 0);
        var blob = new BlobBuilder();
        pe.Serialize(blob);
        using var stream = new MemoryStream(blob.ToArray());

        var report = AotInspector.Read(stream, "mixed.dll");
        Assert.AreEqual("mixed-mode", report.ManagedCodeFormat);
    }

    [TestMethod]
    public void Read_NativeOrInvalidData_DoesNotImplyCompatibility()
    {
        Assert.ThrowsExactly<InspectionException>(() =>
        {
            using var image = new MemoryStream(new byte[32]);
            AotInspector.Read(image, "native.bin");
        });
    }
}
