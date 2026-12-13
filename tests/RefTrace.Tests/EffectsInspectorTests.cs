using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RefTrace.Core;
using RefTrace.Metadata;

namespace RefTrace.Tests
{
    [TestClass]
    public sealed class EffectsInspectorTests(TestContext context)
    {
        private static readonly string TestAssemblyPath = typeof(EffectsInspectorTests).Assembly.Location;

        [TestMethod]
        public void Read_PureMethodHasNoCataloguedEffects()
        {
            var report = EffectsInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.EffectFixtures.PureMath",
                forbidCategories: ["filesystem", "network", "non-determinism", "mutable-static", "sync-over-async"]);

            Assert.IsTrue(report.Passed);
            var add = report.Methods.Single(m => m.Method == "Add");
            Assert.IsTrue(add.PureInScannedAssemblies);
            Assert.IsEmpty(add.Findings);

            var modelReport = EffectsInspector.Read([typeof(GraphQueries).Assembly.Location],
                typeFilter: "RefTrace.Core.GraphQueries", forbidCategories: ["mutable-static"]);
            Assert.IsTrue(modelReport.Passed, "Roslyn <>O method-group delegate caches must not be reported as mutable-static.");
        }

        [TestMethod]
        public void Read_PropagatesTransitiveEffectsWithShortestWitnessPath()
        {
            var report = EffectsInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.EffectFixtures.Pipeline",
                forbidCategories: ["filesystem", "non-determinism"]);

            Assert.IsFalse(report.Passed);
            var entry = report.Methods.Single(m => m.Method == "Entry");
            Assert.IsFalse(entry.PureInScannedAssemblies);

            var fs = entry.Findings.Single(f => f.Category == "filesystem");
            Assert.IsFalse(fs.IsDirect);
            CollectionAssert.AreEqual(
                new[]
                {
                    "RefTrace.EffectFixtures.Pipeline.Entry",
                    "RefTrace.EffectFixtures.Pipeline.Middle",
                    "RefTrace.EffectFixtures.Pipeline.LeafDisk"
                },
                fs.WitnessPath.ToArray());
            Assert.AreEqual("System.IO.File", fs.Evidence.TargetType);

            var clock = entry.Findings.Single(f => f.Category == "non-determinism");
            Assert.IsFalse(clock.IsDirect);
            Assert.AreEqual("System.DateTime", clock.Evidence.TargetType);

            var directOnly = EffectsInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.EffectFixtures.Pipeline",
                methodFilter: "Entry",
                forbidCategories: ["filesystem"],
                directOnly: true);
            Assert.IsTrue(directOnly.Passed);
        }

        [TestMethod]
        public void Read_DetectsMutableStaticLockingSyncOverAsyncAsyncVoidUnsafeAndClosureEffects()
        {
            var report = EffectsInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.EffectFixtures.Hazards");

            Assert.IsTrue(report.Methods.Single(m => m.Method == "MutateSharedCounter")
                .DirectCategories.Contains("mutable-static"));
            Assert.IsFalse(report.Methods.Single(m => m.Method == "ReadOnlyStaticField")
                .DirectCategories.Contains("mutable-static"));
            Assert.IsTrue(report.Methods.Single(m => m.Method == "TakeLock")
                .DirectCategories.Contains("locking"));
            Assert.IsTrue(report.Methods.Single(m => m.Method == "BlockOnTask")
                .DirectCategories.Contains("sync-over-async"));
            Assert.IsFalse(report.Methods.Single(m => m.Method == "ProperAwaitAsync")
                .Findings.Any(f => f.Category == "sync-over-async"),
                "Normal awaited async methods must not be flagged as sync-over-async.");
            Assert.IsTrue(report.Methods.Single(m => m.Method == "UseUnsafe")
                .DirectCategories.Contains("unsafe"));
            Assert.IsTrue(report.Methods.Single(m => m.Method == "LambdaTouchDisk")
                .TransitiveCategories.Contains("filesystem"));

            using var runtimeAsyncVoidPe = CreateAsyncVoidPe(runtimeAsync: true);
            var runtimeAsyncReport = EffectsInspector.Read([(runtimeAsyncVoidPe, "runtime-async-void.dll")], forbidCategories: ["async-void"]);
            Assert.IsFalse(runtimeAsyncReport.Passed);
            Assert.IsTrue(runtimeAsyncReport.Methods.Single(m => m.Method == "FireAndForget").DirectCategories.Contains("async-void"));

            using var stateMachineAsyncVoidPe = CreateAsyncVoidPe(runtimeAsync: false);
            var stateMachineReport = EffectsInspector.Read([(stateMachineAsyncVoidPe, "sm-async-void.dll")], forbidCategories: ["async-void"]);
            Assert.IsFalse(stateMachineReport.Passed);
            Assert.IsTrue(stateMachineReport.Methods.Single(m => m.Method == "FireAndForget").DirectCategories.Contains("async-void"));
        }

        private static MemoryStream CreateAsyncVoidPe(bool runtimeAsync)
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("AsyncVoidFixture.dll"),
                metadata.GetOrAddGuid(new Guid("6b56290c-79c5-40a0-b5bd-7a7b3b349464")), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("AsyncVoidFixture"), new Version(1, 0, 0, 0),
                default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(10, 0, 0, 0),
                default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objectType = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Fixture"), metadata.GetOrAddString("AsyncVoidSample"),
                objectType, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var bodies = new BlobBuilder();
            var instructions = new InstructionEncoder(new BlobBuilder());
            instructions.CodeBuilder.WriteByte((byte)ILOpCode.Ret);
            var offset = new MethodBodyStreamEncoder(bodies).AddMethodBody(instructions);
            var impl = runtimeAsync ? (MethodImplAttributes)((int)MethodImplAttributes.IL | 0x2000) : MethodImplAttributes.IL;
            var method = metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, impl,
                metadata.GetOrAddString("FireAndForget"), metadata.GetOrAddBlob(new byte[] { 0, 0, 1 }), offset,
                MetadataTokens.ParameterHandle(1));
            if (!runtimeAsync)
            {
                var attrType = metadata.AddTypeReference(runtime,
                    metadata.GetOrAddString("System.Runtime.CompilerServices"),
                    metadata.GetOrAddString("AsyncStateMachineAttribute"));
                var attrCtor = metadata.AddMemberReference(attrType, metadata.GetOrAddString(".ctor"),
                    metadata.GetOrAddBlob(new byte[] { 0x20, 1, 1, 0x0e }));
                var blob = new BlobBuilder();
                blob.WriteUInt16(1);
                blob.WriteSerializedString("Fixture.AsyncVoidSample+<FireAndForget>d__0");
                blob.WriteUInt16(0);
                metadata.AddCustomAttribute(method, attrCtor, metadata.GetOrAddBlob(blob));
            }
            var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
                new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly);
            var output = new BlobBuilder();
            pe.Serialize(output);
            return new(output.ToArray());
        }

        [TestMethod]
        public void Read_RejectsUnknownEffectCategory()
        {
            var ex = Assert.ThrowsExactly<InspectionException>(() =>
                EffectsInspector.Read([TestAssemblyPath], forbidCategories: ["telepathy"]));
            Assert.AreEqual("invalid-argument", ex.Code);
        }

        [TestMethod]
        public async Task Cli_Effects_JsonPlainTerminalAndExitCodesWork()
        {
            var pass = await Fixtures.RunCliAsync(context, "effects", TestAssemblyPath,
                "--type", "RefTrace.EffectFixtures.PureMath",
                "--forbid", "filesystem", "--json");
            Assert.AreEqual(0, pass.Exit, pass.Error);
            using var doc = JsonDocument.Parse(pass.Output);
            Assert.AreEqual(2, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.AreEqual("effects", doc.RootElement.GetProperty("kind").GetString());
            Assert.IsTrue(doc.RootElement.GetProperty("data").GetProperty("passed").GetBoolean());

            var fail = await Fixtures.RunCliAsync(context, "effects", TestAssemblyPath,
                "--type", "RefTrace.EffectFixtures.Pipeline",
                "--method", "Entry",
                "--forbid", "filesystem", "--plain");
            Assert.AreEqual(1, fail.Exit);
            Assert.Contains("FAIL", fail.Output);
            Assert.Contains("LeafDisk", fail.Output);

            var rendered = await Fixtures.RunCliAsync(context, "effects", TestAssemblyPath,
                "--type", "RefTrace.EffectFixtures.Pipeline", "--forbid", "filesystem");
            Assert.AreEqual(1, rendered.Exit);
            Assert.Contains("filesystem", rendered.Output);

            var badCat = await Fixtures.RunCliAsync(context, "effects", TestAssemblyPath, "--forbid", "bogus", "--json");
            Assert.AreEqual(2, badCat.Exit);
            Assert.Contains("invalid-argument", badCat.Output);
        }
    }
}

namespace RefTrace.EffectFixtures
{
    public static class PureMath
    {
        public static int Add(int a, int b) => a + b;
    }

    public static class Pipeline
    {
        public static string Entry(string path) => Middle(path);
        private static string Middle(string path) => LeafDisk(path) + LeafClock();
        private static string LeafDisk(string path) => File.ReadAllText(path);
        private static string LeafClock() => DateTime.UtcNow.ToString("O");
    }

    public static class Hazards
    {
        private static int _counter;
        private static readonly int Constant = 42;
        private static readonly Lock Gate = new();

        public static int MutateSharedCounter() => ++_counter;
        public static int ReadOnlyStaticField() => Constant;

        public static int TakeLock()
        {
            lock (Gate) return Constant;
        }

        public static int BlockOnTask(Task<int> task) => task.GetAwaiter().GetResult();

        public static async Task<int> ProperAwaitAsync(Task<int> task) => await task;

        public static int UseUnsafe(int x) => Unsafe.As<int, int>(ref x);

        public static Func<string, bool> LambdaTouchDisk() => static p => File.Exists(p);
    }
}
