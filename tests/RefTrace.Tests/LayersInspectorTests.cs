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
