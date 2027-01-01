using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using RefTrace.Cli;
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
        public async Task Cli_Layers_Mermaid_DrawsTheNamespacesOfTheScannedFiles_CyclesFirst()
        {
            var (exit, text, _) = await Fixtures.RunCliAsync(context, "layers", TestAssemblyPath, "--namespace", "RefTrace.PictureFixtures", "--mermaid");

            Assert.AreEqual(0, exit);
            Assert.AreEqual("""
                flowchart LR
                    ns.RefTrace.PictureFixtures.Api["RefTrace.PictureFixtures.Api"]
                    ns.RefTrace.PictureFixtures.Domain.Orders["RefTrace.PictureFixtures.Domain.Orders"]
                    ns.RefTrace.PictureFixtures.Domain.Stock["RefTrace.PictureFixtures.Domain.Stock"]
                    ns.RefTrace.PictureFixtures.Domain.Orders ==>|1| ns.RefTrace.PictureFixtures.Domain.Stock
                    ns.RefTrace.PictureFixtures.Domain.Stock ==>|2| ns.RefTrace.PictureFixtures.Domain.Orders
                    ns.RefTrace.PictureFixtures.Api -->|1| ns.RefTrace.PictureFixtures.Domain.Orders
                    ns.RefTrace.PictureFixtures.Api -->|1| ns.RefTrace.PictureFixtures.Domain.Stock
                    linkStyle 0,1 stroke:red,stroke-width:3px

                """, text.ReplaceLineEndings("\n"), ignoreCase: false);
        }

        [TestMethod]
        public async Task Cli_Layers_MermaidWithDepth_AddsUpWhatLiesBelow()
        {
            var (_, text, _) = await Fixtures.RunCliAsync(context, "layers", TestAssemblyPath, "--namespace", "RefTrace.PictureFixtures", "--mermaid", "--depth", "3");

            Assert.AreEqual("""
                flowchart LR
                    ns.RefTrace.PictureFixtures.Api["RefTrace.PictureFixtures.Api"]
                    ns.RefTrace.PictureFixtures.Domain["RefTrace.PictureFixtures.Domain"]
                    ns.RefTrace.PictureFixtures.Api -->|2| ns.RefTrace.PictureFixtures.Domain

                """, text.ReplaceLineEndings("\n"), ignoreCase: false);
        }

        // Written as they are, these names end in a parse error. Mermaid 10.9, 11.17 and 13.0 read this text.
        [TestMethod]
        public void RenderLayersMermaid_NamesThatMeanSomethingToMermaid_StayNames()
        {
            var text = CliApplication.RenderLayersMermaid(new(["", "<Impl>.List`1", "end", "Räume.\"A\" #1"], [new("", "<Impl>.List`1", 3, IsInCycle: false)]));

            Assert.AreEqual("""
                flowchart LR
                    ns["(global)"]
                    ns._x3C_Impl_x3E_.List_x60_1["#60;Impl#62;.List#96;1"]
                    ns.end["end"]
                    ns.R_xE4_ume._x22_A_x22__x20__x23_1["Räume.#34;A#34; #35;1"]
                    ns -->|3| ns._x3C_Impl_x3E_.List_x60_1
                """, text.ReplaceLineEndings("\n"));
        }

        [TestMethod]
        public async Task Cli_Layers_NamespacesOnly_LeavesOutTheEdgesAndNothingElse()
        {
            string[] command = ["layers", TestAssemblyPath, "--namespace", "RefTrace.PictureFixtures", "--json"];
            using var full = JsonDocument.Parse((await Fixtures.RunCliAsync(context, command)).Output);
            using var brief = JsonDocument.Parse((await Fixtures.RunCliAsync(context, [.. command, "--namespaces-only"])).Output);
            var (whole, part) = (full.RootElement.GetProperty("data"), brief.RootElement.GetProperty("data"));

            Assert.AreNotEqual(0, whole.GetProperty("edges").GetArrayLength());
            Assert.AreEqual(0, part.GetProperty("edges").GetArrayLength());
            Assert.AreSequenceEqual(
                whole.EnumerateObject().Where(static p => p.Name != "edges").Select(static p => p.ToString()),
                part.EnumerateObject().Where(static p => p.Name != "edges").Select(static p => p.ToString()));
        }

        [TestMethod]
        [DataRow("--mermaid only draws", "--mermaid", "--json")]
        [DataRow("--mermaid only draws", "--mermaid", "--cycles")]
        [DataRow("--mermaid only draws", "--mermaid", "--types")]
        [DataRow("--mermaid only draws", "--mermaid", "--forbid", "RefTrace=>System")]
        [DataRow("--depth belongs to --mermaid", "--depth", "2")]
        [DataRow("--depth belongs to --mermaid", "--mermaid", "--depth", "0")]
        public async Task Cli_Layers_RefusesWhatThePictureCannotShow(string reason, params string[] options)
        {
            var (exit, text, error) = await Fixtures.RunCliAsync(context, ["layers", TestAssemblyPath, .. options]);

            Assert.AreEqual(2, exit);
            Assert.Contains(reason, text + error);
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

        [TestMethod]
        public void Read_DetectsTypeofAndBoxedEnumArgumentsInCustomAttributes()
        {
            var report = LayersInspector.Read(
                [TestAssemblyPath],
                forbidRules: ["RefTrace.LayerFixtures.Domain.*=>RefTrace.LayerFixtures.Infrastructure.*"]);

            Assert.IsFalse(report.Passed);
            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.LayerFixtures.Domain.AttributeTypeofLeak",
                TargetType: "RefTrace.LayerFixtures.Infrastructure.SqlToken",
                Kind: "attribute"
            }), "Fixed typeof(...) custom attribute argument must be recorded as an attribute edge.");
            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.LayerFixtures.Domain.AttributeTypeofLeak",
                TargetType: "RefTrace.LayerFixtures.Infrastructure.SqlDialect",
                Kind: "attribute"
            }), "Boxed enum custom attribute argument must be recorded as an attribute edge.");
            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.LayerFixtures.Domain.AttributeTypeofLeak",
                TargetType: "RefTrace.LayerFixtures.Infrastructure.SqlRecord",
                Kind: "attribute"
            }), "Named typeof(...) custom attribute property must be recorded as an attribute edge.");
            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.LayerFixtures.Domain.AttributeTypeofLeak",
                SourceMember: "Run",
                TargetType: "RefTrace.LayerFixtures.Infrastructure.SqlGateway",
                Kind: "attribute"
            }), "Method custom attribute typeof(...) argument must be recorded as an attribute edge.");
            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.LayerFixtures.Domain.AttributeByteEnumTypeofLeak",
                TargetType: "RefTrace.LayerFixtures.Infrastructure.SqlToken",
                Kind: "attribute"
            }), "Custom attribute with same-assembly non-Int32 enum before typeof(...) must still decode the typeof edge.");
        }
    }
}

// Interfaces have no IL, so the numbers in the picture are the same in Debug and Release.
namespace RefTrace.PictureFixtures.Api
{
    public interface IPage
    {
        Domain.Orders.IOrder Order();

        Domain.Stock.IItem Item();

        Uri Link();
    }
}

namespace RefTrace.PictureFixtures.Domain.Orders
{
    public interface IOrder
    {
        Stock.IItem Item();
    }
}

namespace RefTrace.PictureFixtures.Domain.Stock
{
    public interface IItem
    {
        Orders.IOrder Order();

        Orders.IOrder LastOrder();
    }
}

namespace RefTrace.LayerFixtures.Pure
{
    public sealed class Calculator
    {
        public static int Add(int a, int b) => a + b;
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public sealed class TargetTypeAttribute(Type target, object? tag = null) : Attribute
    {
        public Type Target { get; } = target;
        public object? Tag { get; } = tag;
        public Type? Secondary { get; init; }
    }
}

namespace RefTrace.LayerFixtures.Attributes
{
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class ByteEnumAndTypeAttribute(Infrastructure.ByteSqlDialect dialect, Type target) : Attribute
    {
        public Infrastructure.ByteSqlDialect Dialect { get; } = dialect;
        public Type Target { get; } = target;
    }
}

namespace RefTrace.LayerFixtures.Infrastructure
{
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class SqlMarkerAttribute : Attribute;

    public enum SqlDialect { Postgres = 1 }
    public enum ByteSqlDialect : byte { Postgres = 1 }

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

    [Pure.TargetType(typeof(SqlToken), SqlDialect.Postgres, Secondary = typeof(SqlRecord))]
    public sealed class AttributeTypeofLeak
    {
        [Pure.TargetType(typeof(SqlGateway))]
        public static void Run() { }
    }

    [Attributes.ByteEnumAndType(ByteSqlDialect.Postgres, typeof(SqlToken[,]))]
    public sealed class AttributeByteEnumTypeofLeak;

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
