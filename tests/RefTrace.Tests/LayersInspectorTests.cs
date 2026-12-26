using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using RefTrace.Core;
using RefTrace.Metadata;

namespace RefTrace.Tests
{
    [TestClass]
    public sealed class LayersInspectorTests(TestContext context)
    {
        private static readonly string TestAssemblyPath = typeof(LayersInspectorTests).Assembly.Location;

        [TestMethod]
        public void Read_FindsMetadataAndIlEdgesAndEnforcesForbidRules()
        {
            var report = LayersInspector.Read(
                [TestAssemblyPath],
                forbidRules: ["RefTrace.LayerFixtures.Domain.*=>RefTrace.LayerFixtures.Infrastructure.*"],
                namespaceFilter: "RefTrace.LayerFixtures.*");

            Assert.IsFalse(report.Passed);
            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.LayerFixtures.Domain.LeakyService",
                TargetType: "RefTrace.LayerFixtures.Infrastructure.SqlGateway",
                Kind: "il-call"
            }));
            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.LayerFixtures.Domain.LeakyService",
                TargetType: "RefTrace.LayerFixtures.Infrastructure.SqlToken",
                Kind: "il-call"
            }), "Generic method type arguments in MethodSpecification must be recorded.");
            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.LayerFixtures.Domain.LeakyService",
                TargetType: "RefTrace.LayerFixtures.Infrastructure.SqlMarkerAttribute",
                Kind: "attribute"
            }));
            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.LayerFixtures.Domain.LeakyService",
                TargetType: "RefTrace.LayerFixtures.Infrastructure.SqlRecord",
                Kind: "il-type"
            }));
        }

        [TestMethod]
        public void Read_AttributesAsyncAndLambdaCallsToEnclosingDeclaredType()
        {
            var report = LayersInspector.Read(
                [TestAssemblyPath],
                forbidRules: ["RefTrace.LayerFixtures.Domain=>RefTrace.LayerFixtures.Infrastructure"],
                namespaceFilter: "RefTrace.LayerFixtures.Domain");

            Assert.IsFalse(report.Passed);
            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.LayerFixtures.Domain.AsyncAndClosureLeak",
                TargetType: "RefTrace.LayerFixtures.Infrastructure.SqlGateway"
            }));
            Assert.IsFalse(report.Edges.Any(e => e.SourceType.Contains("<>c", StringComparison.Ordinal)
                || e.SourceType.Contains("d__", StringComparison.Ordinal)
                || e.SourceType.Contains("<>z__", StringComparison.Ordinal)),
                "Compiler-generated closures, collection helpers and state machines must not leak as source types.");
        }

        [TestMethod]
        public void Read_PureTypeOmitsImplicitObjectBaseAndCompilerAttributes()
        {
            var report = LayersInspector.Read(
                [TestAssemblyPath],
                namespaceFilter: "RefTrace.LayerFixtures.Pure");

            Assert.IsTrue(report.Passed);
            Assert.IsEmpty(report.Edges.Where(e => e.SourceType == "RefTrace.LayerFixtures.Pure.Calculator"
                && e.TargetType is "System.Object" or "System.Runtime.CompilerServices.NullableAttribute"));

            var self = LayersInspector.Read([typeof(LayersInspector).Assembly.Location]);
            Assert.IsFalse(self.Edges.Any(e => e.SourceType.Contains("<>z__", StringComparison.Ordinal) || e.SourceNamespace.Length == 0),
                "Nested types inside compiler-generated collection-expression helpers must not leak into global namespace edges.");
        }

        [TestMethod]
        public void Read_DetectsNamespaceAndTypeCyclesDeterministically()
        {
            var nsOnly = LayersInspector.Read(
                [TestAssemblyPath],
                failOnCycles: true,
                includeTypeCycles: false,
                namespaceFilter: "RefTrace.LayerFixtures.Cycle*");

            Assert.IsFalse(nsOnly.Passed);
            var nsCycle = nsOnly.Cycles.Single(c => c.Scope == "namespace");
            CollectionAssert.AreEqual(
                new[] { "RefTrace.LayerFixtures.CycleA", "RefTrace.LayerFixtures.CycleB" },
                nsCycle.Nodes.ToArray());

            var withTypes = LayersInspector.Read(
                [TestAssemblyPath],
                failOnCycles: true,
                includeTypeCycles: true,
                namespaceFilter: "RefTrace.LayerFixtures.TypeCycle");

            Assert.IsFalse(withTypes.Passed);
            Assert.IsFalse(withTypes.Cycles.Any(c => c.Scope == "namespace"));
            var typeCycle = withTypes.Cycles.Single(c => c.Scope == "type");
            CollectionAssert.AreEqual(
                new[] { "RefTrace.LayerFixtures.TypeCycle.Alpha", "RefTrace.LayerFixtures.TypeCycle.Beta" },
                typeCycle.Nodes.ToArray());
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("NoSeparator")]
        [DataRow("=>Target")]
        [DataRow("Source=>")]
        [DataRow("A=>B=>C")]
        public void ParseRule_RejectsMalformedRules(string rule)
        {
            var ex = Assert.ThrowsExactly<InspectionException>(() => LayersInspector.ParseRule(rule));
            Assert.AreEqual("invalid-argument", ex.Code);
        }

        [TestMethod]
        public async Task Cli_Layers_JsonPlainTerminalAndExitCodesWork()
        {
            var pass = await Fixtures.RunCliAsync(context, "layers", TestAssemblyPath,
                "--namespace", "RefTrace.LayerFixtures.Pure",
                "--forbid", "RefTrace.LayerFixtures.Pure.*=>RefTrace.LayerFixtures.Infrastructure.*",
                "--cycles", "--json");
            Assert.AreEqual(0, pass.Exit, pass.Error);
            using var passDoc = JsonDocument.Parse(pass.Output);
            Assert.AreEqual(2, passDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.AreEqual("layers", passDoc.RootElement.GetProperty("kind").GetString());
            Assert.IsTrue(passDoc.RootElement.GetProperty("data").GetProperty("passed").GetBoolean());

            var fail = await Fixtures.RunCliAsync(context, "layers", TestAssemblyPath,
                "--namespace", "RefTrace.LayerFixtures.Domain",
                "--forbid", "RefTrace.LayerFixtures.Domain.*=>RefTrace.LayerFixtures.Infrastructure.*",
                "--plain");
            Assert.AreEqual(1, fail.Exit);
            Assert.Contains("FAIL", fail.Output);
            Assert.Contains("SqlGateway", fail.Output);

            var rendered = await Fixtures.RunCliAsync(context, "layers", TestAssemblyPath,
                "--namespace", "RefTrace.LayerFixtures.Cycle*", "--cycles");
            Assert.AreEqual(1, rendered.Exit);
            Assert.Contains("CycleA", rendered.Output);

            var badRule = await Fixtures.RunCliAsync(context, "layers", TestAssemblyPath, "--forbid", "broken", "--json");
            Assert.AreEqual(2, badRule.Exit);
            Assert.Contains("invalid-argument", badRule.Output);
        }

        [TestMethod]
        public void Read_IncludesFileLocalTypesAndLdtokenFieldMemberReferences()
        {
            RefTrace.LayerFixtures.Domain.FileScopedDomainLeak.Run();
            var fileLocalReport = LayersInspector.Read(
                [TestAssemblyPath],
                forbidRules: ["RefTrace.LayerFixtures.Domain.*=>RefTrace.LayerFixtures.Infrastructure.*"],
                namespaceFilter: "RefTrace.LayerFixtures.Domain");

            Assert.IsFalse(fileLocalReport.Passed);
            Assert.IsTrue(fileLocalReport.Violations.Any(v =>
                v.SourceType.Contains("FileScopedDomainLeak", StringComparison.Ordinal)
                && v.TargetType == "RefTrace.LayerFixtures.Infrastructure.SqlGateway"
                && v.Kind == "il-call"),
                "Hand-written file-local types must not be dropped as compiler-generated.");

            using var pe = CreateFieldTokenMemberRefPe();
            var fieldReport = LayersInspector.Read(
                [(pe, "field-token.dll")],
                forbidRules: ["Domain.*=>Infra.*"]);

            Assert.IsFalse(fieldReport.Passed);
            Assert.IsTrue(fieldReport.Violations.Any(v => v is
            {
                SourceType: "Domain.FieldTokenReader",
                TargetType: "Infra.SecretFields",
                Kind: "il-field"
            }), "ldtoken on a field MemberReference must be recorded as an il-field edge.");
        }

        private static MemoryStream CreateFieldTokenMemberRefPe()
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("FieldTokenFixture.dll"),
                metadata.GetOrAddGuid(new Guid("a1b2c3d4-e5f6-4789-9abc-def012345678")), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("FieldTokenFixture"), new Version(1, 0, 0, 0),
                default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0),
                default, default, 0, default);
            var infraAsm = metadata.AddAssemblyReference(metadata.GetOrAddString("InfraAssembly"), new Version(1, 0, 0, 0),
                default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Domain"), metadata.GetOrAddString("FieldTokenReader"),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var targetType = metadata.AddTypeReference(infraAsm, metadata.GetOrAddString("Infra"), metadata.GetOrAddString("SecretFields"));
            var fieldSig = new BlobBuilder();
            new BlobEncoder(fieldSig).FieldSignature().Int32();
            var fieldRef = metadata.AddMemberReference(targetType, metadata.GetOrAddString("Marker"), metadata.GetOrAddBlob(fieldSig));

            var il = new InstructionEncoder(new BlobBuilder());
            il.OpCode(ILOpCode.Ldtoken);
            il.Token(fieldRef);
            il.OpCode(ILOpCode.Pop);
            il.OpCode(ILOpCode.Ret);

            var bodies = new BlobBuilder();
            var offset = new MethodBodyStreamEncoder(bodies).AddMethodBody(il);
            var methodSig = new BlobBuilder();
            new BlobEncoder(methodSig).MethodSignature().Parameters(0, r => r.Void(), _ => { });
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("ReadToken"), metadata.GetOrAddBlob(methodSig), offset, MetadataTokens.ParameterHandle(1));

            var output = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
                new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
            return new(output.ToArray());
        }
    }
}

namespace RefTrace.LayerFixtures.Pure
{
    public sealed class Calculator
    {
        public static int Add(int a, int b) => a + b;
    }
}

namespace RefTrace.LayerFixtures.Infrastructure
{
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class SqlMarkerAttribute : Attribute;

    public sealed class SqlToken;
    public sealed class SqlRecord;

    public static class SqlGateway
    {
        public static void Execute() { }
        public static T Resolve<T>() where T : new() => new();
    }
}

namespace RefTrace.LayerFixtures.Domain
{
    using Infrastructure;

    [SqlMarker]
    public sealed class LeakyService
    {
        public static Type Run()
        {
            SqlGateway.Execute();
            _ = SqlGateway.Resolve<SqlToken>();
            return typeof(SqlRecord);
        }
    }

    public sealed class AsyncAndClosureLeak
    {
        public static async Task ExecuteAsync()
        {
            await Task.Yield();
            Action action = static () => SqlGateway.Execute();
            action();
        }
    }

    file sealed class FileScopedDomainLeak
    {
        public static void Run() => SqlGateway.Execute();
    }
}

namespace RefTrace.LayerFixtures.CycleA
{
    using CycleB;

    public sealed class NodeA
    {
        public NodeB? Peer { get; set; }
    }
}

namespace RefTrace.LayerFixtures.CycleB
{
    using CycleA;

    public sealed class NodeB
    {
        public NodeA? Peer { get; set; }
    }
}

namespace RefTrace.LayerFixtures.TypeCycle
{
    public sealed class Alpha
    {
        public Beta? Other { get; set; }
    }

    public sealed class Beta
    {
        public Alpha? Other { get; set; }
    }
}
