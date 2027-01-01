using System.CodeDom.Compiler;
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
    public sealed class ShapesInspectorTests(TestContext context)
    {
        private static readonly string TestAssemblyPath = typeof(ShapesInspectorTests).Assembly.Location;

        [TestMethod]
        public void Read_FindsUnreachablePrivateAndInternalMethodsWhileKeepingLiveAndDelegateTargetsReachable()
        {
            var report = ShapesInspector.Read(
                [TestAssemblyPath],
                failOnKinds: ["unreachable"],
                typeFilter: "RefTrace.ShapeFixtures.Reachability*");

            Assert.IsFalse(report.Passed);
            Assert.IsTrue(report.UnreachableMethods.Any(m => m is
            {
                Type: "RefTrace.ShapeFixtures.ReachabilityOrphan",
                Method: "OrphanInternal",
                Visibility: "internal"
            }));
            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Method == "LiveHelper"));
            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Method == "DelegateTarget"));
            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Method == "Entry"));

            using var privatePe = CreatePrivateOrphanPe();
            var privateReport = ShapesInspector.Read([(privatePe, "private-orphan.dll")], failOnKinds: ["unreachable"]);
            Assert.IsFalse(privateReport.Passed);
            Assert.IsTrue(privateReport.UnreachableMethods.Any(m => m is
            {
                Method: "OrphanPrivate",
                Visibility: "private"
            }));
            Assert.IsFalse(privateReport.UnreachableMethods.Any(m => m.Method == "PublicEntry"));

            var metadataSelf = ShapesInspector.Read([typeof(ShapesInspector).Assembly.Location]);
            Assert.IsFalse(metadataSelf.UnreachableMethods.Any(m => m.Method is "<Clone>$" or "Deconstruct"),
                "Compiler-synthesized record methods must not be reported as unreachable dead code.");
        }

        private static MemoryStream CreatePrivateOrphanPe()
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("ReachFixture.dll"),
                metadata.GetOrAddGuid(new Guid("0f4d88c4-631e-4ec6-9f97-112233445566")), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("ReachFixture"), new Version(1, 0, 0, 0),
                default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(10, 0, 0, 0),
                default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objectType = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Fixture"), metadata.GetOrAddString("Sample"),
                objectType, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var bodies = new BlobBuilder();
            var streamEncoder = new MethodBodyStreamEncoder(bodies);
            var retIl = new InstructionEncoder(new BlobBuilder());
            retIl.CodeBuilder.WriteByte((byte)ILOpCode.Ret);
            var entryOffset = streamEncoder.AddMethodBody(retIl);
            var orphanOffset = streamEncoder.AddMethodBody(retIl);
            var sig = metadata.GetOrAddBlob(new byte[] { 0, 0, 1 });
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("PublicEntry"), sig, entryOffset, MetadataTokens.ParameterHandle(1));
            metadata.AddMethodDefinition(MethodAttributes.Private | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("OrphanPrivate"), sig, orphanOffset, MetadataTokens.ParameterHandle(1));

            var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
                new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly);
            var output = new BlobBuilder();
            pe.Serialize(output);
            return new(output.ToArray());
        }

        [TestMethod]
        public void Read_DetectsDiCaptiveDependenciesAndConstructorCycles()
        {
            var report = ShapesInspector.Read(
                [TestAssemblyPath],
                failOnKinds: ["captive-dependency", "ctor-cycle"],
                typeFilter: "RefTrace.ShapeFixtures.*Di*");

            Assert.IsFalse(report.Passed);
            Assert.IsTrue(report.DiRegistrations.Any(r => r is
            {
                Lifetime: "singleton",
                ServiceType: "RefTrace.ShapeFixtures.DiRootService",
                ImplementationType: "RefTrace.ShapeFixtures.DiRootService"
            }));
            Assert.IsTrue(report.DiRegistrations.Any(r => r is
            {
                Lifetime: "scoped",
                ServiceType: "RefTrace.ShapeFixtures.IDiScopedStore",
                ImplementationType: "RefTrace.ShapeFixtures.DiScopedStore"
            }));

            var captive = report.CaptiveDependencies.Single(c => c.SingletonImplementation == "RefTrace.ShapeFixtures.DiRootService");
            Assert.AreEqual("RefTrace.ShapeFixtures.IDiScopedStore", captive.CapturedService);
            Assert.AreEqual("scoped", captive.CapturedLifetime);
            Assert.IsGreaterThanOrEqualTo(2, captive.Chain.Count);

            var cycle = report.ConstructorCycles.Single();
            CollectionAssert.AreEqual(
                new[] { "RefTrace.ShapeFixtures.DiCycleA", "RefTrace.ShapeFixtures.DiCycleB" },
                cycle.Nodes.ToArray());
        }

        [TestMethod]
        public void Read_DetectsDecoratorAndCompositeShapes()
        {
            var report = ShapesInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.ShapeFixtures.*Decorator*");

            var decorator = report.Decorators.Single(d => d.Type == "RefTrace.ShapeFixtures.DecoratorLoggingHandler");
            Assert.AreEqual("decorator", decorator.Kind);
            Assert.AreEqual("RefTrace.ShapeFixtures.IDecoratorHandler", decorator.ServiceType);
            Assert.Contains("Handle", decorator.DelegatedMethods);

            var composite = report.Decorators.Single(d => d.Type == "RefTrace.ShapeFixtures.DecoratorCompositeHandler");
            Assert.AreEqual("composite", composite.Kind);
            Assert.AreEqual("RefTrace.ShapeFixtures.IDecoratorHandler", composite.ServiceType);
            Assert.Contains("Handle", composite.DelegatedMethods);
        }

        [TestMethod]
        public void Read_ExtractsBuiltInAndCustomStringKeyedGateCalls()
        {
            var report = ShapesInspector.Read(
                [TestAssemblyPath],
                gateCallPatterns: ["RefTrace.ShapeFixtures.GateFlags.IsEnabled"],
                typeFilter: "RefTrace.ShapeFixtures.Gate*");

            Assert.IsTrue(report.Gates.Any(g => g is
            {
                GateType: "System.AppContext",
                GateMethod: "TryGetSwitch",
                Key: "RefTrace.Feature.FastPath"
            }));
            Assert.IsTrue(report.Gates.Any(g => g is
            {
                GateType: "System.Environment",
                GateMethod: "GetEnvironmentVariable",
                Key: "REFTRACE_GATE_TEST"
            }));
            Assert.IsTrue(report.Gates.Any(g => g is
            {
                GateType: "RefTrace.ShapeFixtures.GateFlags",
                GateMethod: "IsEnabled",
                Key: "cli-enable-banked-quota-resets"
            }));
        }

        [TestMethod]
        public void Read_RejectsUnknownFailOnKind()
        {
            var ex = Assert.ThrowsExactly<InspectionException>(() =>
                ShapesInspector.Read([TestAssemblyPath], failOnKinds: ["vibes"]));
            Assert.AreEqual("invalid-argument", ex.Code);
        }

        [TestMethod]
        public async Task Cli_Shapes_JsonPlainTerminalAndExitCodesWork()
        {
            var pass = await Fixtures.RunCliAsync(context, "shapes", TestAssemblyPath,
                "--type", "RefTrace.ShapeFixtures.Decorator*",
                "--fail-on", "captive-dependency", "--fail-on", "ctor-cycle", "--json");
            Assert.AreEqual(0, pass.Exit, pass.Error);
            using var doc = JsonDocument.Parse(pass.Output);
            Assert.AreEqual(2, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.AreEqual("shapes", doc.RootElement.GetProperty("kind").GetString());
            Assert.IsTrue(doc.RootElement.GetProperty("data").GetProperty("passed").GetBoolean());

            var fail = await Fixtures.RunCliAsync(context, "shapes", TestAssemblyPath,
                "--type", "RefTrace.ShapeFixtures.Di*",
                "--fail-on", "captive-dependency", "--plain");
            Assert.AreEqual(1, fail.Exit);
            Assert.Contains("captive-dependency", fail.Output);

            var rendered = await Fixtures.RunCliAsync(context, "shapes", TestAssemblyPath,
                "--type", "RefTrace.ShapeFixtures.Gate*",
                "--gate-call", "RefTrace.ShapeFixtures.GateFlags.IsEnabled");
            Assert.AreEqual(0, rendered.Exit);
            Assert.Contains("cli-enable-banked-quota-resets", rendered.Output);

            var badKind = await Fixtures.RunCliAsync(context, "shapes", TestAssemblyPath, "--fail-on", "bogus", "--json");
            Assert.AreEqual(2, badKind.Exit);
            Assert.Contains("invalid-argument", badKind.Output);
        }

        [TestMethod]
        public void Read_FindsConstructorCycle_WhenTypeFilterMatchesOnlyOneParticipant()
        {
            var report = ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.ShapeFixtures.DiCycleA");
            Assert.IsTrue(report.ConstructorCycles.Any(c =>
                c.Nodes.Contains("RefTrace.ShapeFixtures.DiCycleA") &&
                c.Nodes.Contains("RefTrace.ShapeFixtures.DiCycleB")));
        }

        [TestMethod]
        public void Read_PropagatesReachabilityThroughExplicitInterfaceGenericAndTransitiveOverrides_AndSeparatesGenericOverloads()
        {
            var report = ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.ShapeFixtures.Override*");
            var names = report.UnreachableMethods.Select(m => $"{m.Type}.{m.Method}").ToArray();

            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Method == "ExplicitHelper"),
                "Private helper invoked from an explicit interface implementation must be reachable.");
            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Method == "GrandChildHelper"),
                "Private helper invoked from a multi-hop inherited override (with an intermediate non-overriding class) must be reachable.");
            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Method == "OrderEnvelopeHelper"),
                "Generic interface method IOverrideGenericHandler<T>.Handle(OverrideEnvelope<T>) must reach OrderHandler.Handle(OverrideEnvelope<OverrideOrder>).");
            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Method == "OrderRawHelper"),
                "Generic interface method IOverrideGenericHandler<T>.HandleRaw(T) must reach OrderHandler.HandleRaw(OverrideOrder).");
            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Method == "UsedListIntHelper"),
                "Overload Parse(List<int>) is called and its helper must be reachable.");
            Assert.IsTrue(report.UnreachableMethods.Any(m => m.Method == "UnusedListStringHelper"),
                $"Overload Parse(List<string>) is uncalled and must not collide with Parse(List<int>). Found: {string.Join(", ", names)}");
        }

        [TestMethod]
        public void Read_DistinguishesSameNamedTypesAcrossTwoAssemblies()
        {
            using var publicAsm = CreateSameNamedTypePe("SameNamePublic", TypeAttributes.Public, "PublicWork");
            using var internalAsm = CreateSameNamedTypePe("SameNameInternal", TypeAttributes.NotPublic, "InternalOrphan");

            var report = ShapesInspector.Read([(publicAsm, "SameNamePublic.dll"), (internalAsm, "SameNameInternal.dll")]);

            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Assembly == "SameNamePublic" && m.Method == "PublicWork"));
            Assert.IsTrue(report.UnreachableMethods.Any(m => m.Assembly == "SameNameInternal" && m.Method == "InternalOrphan"));
        }

        [TestMethod]
        public void Read_TreatsAppliedCustomAttributeConstructorsAsReachableAndFlagsUnusedAttributes()
        {
            var report = ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.ShapeFixtures.*MarkerAttribute");
            var names = report.UnreachableMethods.Select(m => $"{m.Type}.{m.Method}").ToArray();

            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Type == "RefTrace.ShapeFixtures.AppliedMarkerAttribute" && m.Method == ".ctor"),
                $"Applied custom attribute constructor must be reachable. Found: {string.Join(", ", names)}");
            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Method == "AppliedAttrHelper"),
                $"Helper invoked by applied custom attribute constructor must be reachable. Found: {string.Join(", ", names)}");
            Assert.IsTrue(report.UnreachableMethods.Any(m => m.Type == "RefTrace.ShapeFixtures.UnusedMarkerAttribute" && m.Method == ".ctor"),
                $"Unused internal custom attribute constructor must still be reported as unreachable. Found: {string.Join(", ", names)}");
            Assert.IsTrue(report.UnreachableMethods.Any(m => m.Method == "UnusedAttrHelper"),
                $"Helper on unused internal attribute must still be reported as unreachable. Found: {string.Join(", ", names)}");
        }

        [TestMethod]
        public void Read_SkipsGeneratedCodeTypesAndPropertiesWhileFlaggingUserMethods()
        {
            var report = ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.ShapeFixtures.GeneratedFixture*");
            var names = report.UnreachableMethods.Select(m => $"{m.Type}.{m.Method}").ToArray();

            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Type.StartsWith("RefTrace.ShapeFixtures.GeneratedFixtureContext", StringComparison.Ordinal)),
                $"[GeneratedCode] type and its nested helpers must not be reported as unreachable. Found: {string.Join(", ", names)}");
            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Method == "get_GeneratedValue"),
                $"Property accessor whose property carries [GeneratedCode] must not be reported as unreachable. Found: {string.Join(", ", names)}");
            Assert.IsTrue(report.UnreachableMethods.Any(m => m.Type == "RefTrace.ShapeFixtures.GeneratedFixtureUserHost" && m.Method == "DeadUserMethod"),
                $"Hand-written unreachable method next to a [GeneratedCode] property must still be reported. Found: {string.Join(", ", names)}");

            var cliReport = ShapesInspector.Read([
                typeof(RefTrace.Cli.CliApplication).Assembly.Location,
                typeof(DependencyGraph).Assembly.Location
            ]);
            Assert.IsFalse(cliReport.UnreachableMethods.Any(m => m.Type == "RefTrace.Cli.RefTraceJsonContext"),
                "STJ source-generated JsonSerializerContext members must not be reported as unreachable.");
            Assert.IsFalse(cliReport.UnreachableMethods.Any(m => m.Type == "Ward.FunctionalCoreAttribute"),
                "Applied internal [Ward.FunctionalCore] attribute constructor must not be reported as unreachable.");
        }

        [TestMethod]
        public void Read_SeparatesClosedGenericDiServicesAndMultiDimOverloadsAndFileLocalDeadCode()
        {
            var diReport = ShapesInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.ShapeFixtures.GenericDi*");

            Assert.IsFalse(diReport.CaptiveDependencies.Any(c => c.SingletonImplementation == "RefTrace.ShapeFixtures.GenericDiOrderConsumer"),
                "Singleton depending on singleton IGenericDiHandler<GenericDiOrder> must not be flagged because another closed instantiation is scoped.");
            var realCaptive = diReport.CaptiveDependencies.Single(c => c.SingletonImplementation == "RefTrace.ShapeFixtures.GenericDiInvoiceConsumer");
            Assert.Contains("GenericDiInvoice", realCaptive.CapturedService, StringComparison.Ordinal);
            Assert.AreEqual("scoped", realCaptive.CapturedLifetime);

            Assert.IsFalse(diReport.CaptiveDependencies.Any(c => c.SingletonImplementation == "RefTrace.ShapeFixtures.GenericDiTypeofOrderConsumer"),
                "Non-generic AddSingleton(typeof(IGenericDiHandler<GenericDiOrder>), ...) must preserve generic arguments.");

            var genericDecorator = diReport.Decorators.Single(d => d.Type == "RefTrace.ShapeFixtures.GenericDiOrderDecorator");
            Assert.AreEqual("decorator", genericDecorator.Kind);
            Assert.AreEqual("RefTrace.ShapeFixtures.IGenericDiHandler`1", genericDecorator.ServiceType);
            Assert.Contains("Handle", genericDecorator.DelegatedMethods);

            var multiDimReport = ShapesInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.ShapeFixtures.MultiDimOverload*");
            Assert.IsFalse(multiDimReport.UnreachableMethods.Any(m => m.Method == "Used1D"),
                "Called 1D int[] overload helper must remain reachable.");
            Assert.IsTrue(multiDimReport.UnreachableMethods.Any(m => m.Method == "Unused2D"),
                "Uncalled 2D int[,] overload must not collide with 1D int[] overload.");

            Assert.IsNotNull(typeof(RefTrace.ShapeFixtures.FileScopedDeadShape));
            var fileLocalReport = ShapesInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.ShapeFixtures.*FileScopedDeadShape");
            Assert.IsTrue(fileLocalReport.UnreachableMethods.Any(m => m.Method == "DeadFileLocalMethod"),
                "Hand-written file-local class dead method must be reported as unreachable.");
        }

        [TestMethod]
        public void Read_TreatsJsonConstructorAndJsonIncludeMembersOnReachableTypesAsReachable()
        {
            var report = ShapesInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.ShapeFixtures.JsonAttr*");
            var names = report.UnreachableMethods.Select(m => $"{m.Type}.{m.Method}").ToArray();

            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Type == "RefTrace.ShapeFixtures.JsonAttrPayload" && m.Method == ".ctor"),
                $"[JsonConstructor] on a reachable type must be reachable even when another constructor is called. Found: {string.Join(", ", names)}");
            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Type == "RefTrace.ShapeFixtures.JsonAttrPayload" && m.Method is "get_Secret" or "set_Secret"),
                $"[JsonInclude] property accessors on a reachable type must be reachable. Found: {string.Join(", ", names)}");
            Assert.IsTrue(report.UnreachableMethods.Any(m => m.Type == "RefTrace.ShapeFixtures.JsonAttrPayload" && m.Method == "DeadHelper"),
                $"Unreferenced private helper on the same type must remain unreachable. Found: {string.Join(", ", names)}");
            Assert.IsTrue(report.UnreachableMethods.Any(m => m.Type == "RefTrace.ShapeFixtures.JsonAttrDeadPayload" && m.Method == ".ctor"),
                $"[JsonConstructor] on an unreachable internal type must still be reported as unreachable. Found: {string.Join(", ", names)}");
        }

        private static MemoryStream CreateSameNamedTypePe(string assemblyName, TypeAttributes visibility, string methodName)
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString(assemblyName + ".dll"),
                metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
            metadata.AddAssembly(metadata.GetOrAddString(assemblyName), new Version(1, 0, 0, 0),
                default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(10, 0, 0, 0),
                default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objectType = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            metadata.AddTypeDefinition(visibility, metadata.GetOrAddString("Shared"), metadata.GetOrAddString("DupWorker"),
                objectType, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var bodies = new BlobBuilder();
            var streamEncoder = new MethodBodyStreamEncoder(bodies);
            var retIl = new InstructionEncoder(new BlobBuilder());
            retIl.CodeBuilder.WriteByte((byte)ILOpCode.Ret);
            var bodyOffset = streamEncoder.AddMethodBody(retIl);
            var sig = metadata.GetOrAddBlob(new byte[] { 0, 0, 1 });
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString(methodName), sig, bodyOffset, MetadataTokens.ParameterHandle(1));

            var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
                new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly);
            var output = new BlobBuilder();
            pe.Serialize(output);
            return new(output.ToArray());
        }
    }
}

namespace RefTrace.ShapeFixtures
{
    public sealed class ReachabilitySample
    {
        public static int Entry(int x)
        {
            Func<int, int> fn = DelegateTarget;
            return LiveHelper(x) + fn(x);
        }

        private static int LiveHelper(int x) => x + 1;
        private static int DelegateTarget(int x) => x * 2;
    }

    internal static class ReachabilityOrphan
    {
        internal static int OrphanInternal(int x) => x - 99;
    }

    public static class DiMiniContainer
    {
        public static Type AddSingleton<TImpl>() => typeof(TImpl);
        public static (Type, Type) AddScoped<TService, TImpl>() => (typeof(TService), typeof(TImpl));
    }

    public interface IDiScopedStore
    {
        string Read();
    }

    public sealed class DiScopedStore : IDiScopedStore
    {
        public string Read() => "ok";
    }

    public sealed class DiRootService(IDiScopedStore store)
    {
        public string Run() => store.Read();
    }

    public sealed class DiCycleA(DiCycleB b)
    {
        public DiCycleB Peer { get; } = b;
    }

    public sealed class DiCycleB(DiCycleA a)
    {
        public DiCycleA Peer { get; } = a;
    }

    public static class DiBootstrapper
    {
        public static (Type, (Type, Type)) Register()
            => (DiMiniContainer.AddSingleton<DiRootService>(), DiMiniContainer.AddScoped<IDiScopedStore, DiScopedStore>());
    }

    public interface IDecoratorHandler
    {
        int Handle(int value);
    }

    public sealed class DecoratorLoggingHandler(IDecoratorHandler inner) : IDecoratorHandler
    {
        public int Handle(int value) => inner.Handle(value);
    }

    public sealed class DecoratorCompositeHandler(IReadOnlyList<IDecoratorHandler> handlers) : IDecoratorHandler
    {
        public int Handle(int value)
        {
            var sum = 0;
            foreach (var handler in handlers) sum += handler.Handle(value);
            return sum;
        }
    }

    public static class GateFlags
    {
        public static bool IsEnabled(string flag) => flag.Length > 0;
    }

    public static class GateReader
    {
        public static bool CheckAll()
        {
            var a = AppContext.TryGetSwitch("RefTrace.Feature.FastPath", out var enabled) && enabled;
            var b = Environment.GetEnvironmentVariable("REFTRACE_GATE_TEST") is not null;
            var c = GateFlags.IsEnabled("cli-enable-banked-quota-resets");
            return a || b || c;
        }
    }

    public interface IOverrideContract
    {
        int Execute();
    }

    internal sealed class OverrideExplicitImpl : IOverrideContract
    {
        int IOverrideContract.Execute() => ExplicitHelper();
        private static int ExplicitHelper() => 1;
    }

    internal abstract class OverrideMidBase : IOverrideContract
    {
        public virtual int Execute() => 0;
    }

    // Intermediate class with no override: forces transitive ancestor walk across a non-overriding hop.
    internal abstract class OverridePassthrough : OverrideMidBase
    {
    }

    internal sealed class OverrideGrandChild : OverridePassthrough
    {
        public override int Execute() => GrandChildHelper();
        private static int GrandChildHelper() => 2;
    }

    public sealed class OverrideEnvelope<T>(T value)
    {
        public T Value { get; } = value;
    }

    public sealed record OverrideOrder(int Id);

    public interface IOverrideGenericHandler<T>
    {
        int Handle(OverrideEnvelope<T> envelope);
        int HandleRaw(T value);
    }

    internal sealed class OverrideOrderHandler : IOverrideGenericHandler<OverrideOrder>
    {
        public int Handle(OverrideEnvelope<OverrideOrder> envelope) => OrderEnvelopeHelper(envelope.Value.Id);
        public int HandleRaw(OverrideOrder value) => OrderRawHelper(value.Id);
        private static int OrderEnvelopeHelper(int id) => id + 10;
        private static int OrderRawHelper(int id) => id + 20;
    }

    public static class OverrideCaller
    {
        public static int Run(IOverrideContract contract, IOverrideGenericHandler<OverrideOrder> handler, OverrideOrder order)
            => contract.Execute() + handler.Handle(new(order)) + handler.HandleRaw(order) + OverrideGenericHost.Entry();
    }

    internal static class OverrideGenericHost
    {
        internal static int Entry() => Parse([1]);
        internal static int Parse(List<int> items) => UsedListIntHelper(items.Count);
        internal static int Parse(List<string> items) => UnusedListStringHelper(items.Count);
        private static int UsedListIntHelper(int n) => n + 1;
        internal static int UnusedListStringHelper(int n) => n + 2;
    }

    [AttributeUsage(AttributeTargets.Class)]
    internal sealed class AppliedMarkerAttribute : Attribute
    {
        public AppliedMarkerAttribute()
        {
            _ = AppliedAttrHelper();
        }

        private static int AppliedAttrHelper() => 42;
    }

    [AttributeUsage(AttributeTargets.Class)]
    internal sealed class UnusedMarkerAttribute : Attribute
    {
        public UnusedMarkerAttribute()
        {
            _ = UnusedAttrHelper();
        }

        private static int UnusedAttrHelper() => 99;
    }

    [AppliedMarker]
    public sealed class AttributeMarkerHost;

    [GeneratedCode("System.Text.Json.SourceGeneration", "11.0")]
    internal sealed class GeneratedFixtureContext
    {
        public int Payload => 1;

        internal static class NestedHelper
        {
            public static int Read() => 2;
        }
    }

    internal static class GeneratedFixtureUserHost
    {
        [GeneratedCode("TestGenerator", "1.0")]
        internal static int GeneratedValue => 3;

        internal static int DeadUserMethod() => 4;
    }

    public static class GenericDiContainer
    {
        public static (Type, Type) AddSingleton<TService, TImpl>() => (typeof(TService), typeof(TImpl));
        public static Type AddSingleton<TImpl>() => typeof(TImpl);
        public static (Type, Type) AddSingleton(Type serviceType, Type implType) => (serviceType, implType);
        public static (Type, Type) AddScoped<TService, TImpl>() => (typeof(TService), typeof(TImpl));
    }

    public sealed record GenericDiOrder(int Id);
    public sealed record GenericDiInvoice(int Id);

    public interface IGenericDiHandler<T>
    {
        int Handle(T item);
    }

    public sealed class GenericDiOrderHandler : IGenericDiHandler<GenericDiOrder>
    {
        public int Handle(GenericDiOrder item) => item.Id;
    }

    public sealed class GenericDiInvoiceHandler : IGenericDiHandler<GenericDiInvoice>
    {
        public int Handle(GenericDiInvoice item) => item.Id;
    }

    public sealed class GenericDiOrderConsumer(IGenericDiHandler<GenericDiOrder> handler)
    {
        public int Run(GenericDiOrder item) => handler.Handle(item);
    }

    public sealed class GenericDiInvoiceConsumer(IGenericDiHandler<GenericDiInvoice> handler)
    {
        public int Run(GenericDiInvoice item) => handler.Handle(item);
    }

    public sealed class GenericDiTypeofOrderConsumer(IGenericDiHandler<GenericDiOrder> handler)
    {
        public int Run(GenericDiOrder item) => handler.Handle(item);
    }

    public sealed class GenericDiOrderDecorator(IGenericDiHandler<GenericDiOrder> inner) : IGenericDiHandler<GenericDiOrder>
    {
        public int Handle(GenericDiOrder item) => inner.Handle(item);
    }

    public static class GenericDiBootstrapper
    {
        public static object Register() =>
        (
            GenericDiContainer.AddSingleton<IGenericDiHandler<GenericDiOrder>, GenericDiOrderHandler>(),
            GenericDiContainer.AddSingleton(typeof(IGenericDiHandler<GenericDiOrder>), typeof(GenericDiOrderHandler)),
            GenericDiContainer.AddScoped<IGenericDiHandler<GenericDiInvoice>, GenericDiInvoiceHandler>(),
            GenericDiContainer.AddSingleton<GenericDiOrderConsumer>(),
            GenericDiContainer.AddSingleton<GenericDiInvoiceConsumer>(),
            GenericDiContainer.AddSingleton<GenericDiTypeofOrderConsumer>()
        );
    }

    public static class MultiDimOverloadHost
    {
        public static int Entry() => Sum(new int[1]);
        internal static int Sum(int[] values) => Used1D(values.Length);
        internal static int Sum(int[,] values) => Unused2D(values.Length);
        internal static int Used1D(int n) => n + 1;
        internal static int Unused2D(int n) => n + 2;
    }

    file sealed class FileScopedDeadShape
    {
        internal static int DeadFileLocalMethod() => 7;
    }

    public static class JsonAttrCaller
    {
        public static object Make() => new JsonAttrPayload(1);
    }

    internal sealed class JsonAttrPayload
    {
        public JsonAttrPayload(int value) => Value = value;

        [System.Text.Json.Serialization.JsonConstructor]
        internal JsonAttrPayload(int value, string secret)
        {
            Value = value;
            Secret = secret;
        }

        private string _secret = "";

        public int Value { get; }

        [System.Text.Json.Serialization.JsonInclude]
        internal string Secret { get => _secret; set => _secret = value; }

        internal static int DeadHelper() => 42;
    }

    internal sealed class JsonAttrDeadPayload
    {
        [System.Text.Json.Serialization.JsonConstructor]
        internal JsonAttrDeadPayload(int value) => Value = value;

        public int Value { get; }
    }
}
