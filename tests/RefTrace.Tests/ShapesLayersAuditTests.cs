using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RefTrace.AuditFixtures.Shapes;
using RefTrace.Core;
using RefTrace.Metadata;

[assembly: NamesAType(typeof(NamedPage), "mvc.1.0.razor-page")]

namespace RefTrace.Tests
{
    [TestClass]
    public sealed class ShapesLayersAuditTests
    {
        private static readonly string TestAssemblyPath = typeof(ShapesLayersAuditTests).Assembly.Location;

        [TestMethod]
        public void Layers_PreservesCrossAssemblySameNameEdge_AndSeparatesCrossAssemblyTypeCycles()
        {
            // 1. Cross-assembly same-name edge: AsmA:Shared.Widget -> AsmB:Shared.Widget must not be dropped as self-edge.
            using var asmA = CreateCallingPe("AuditAsmA", "Shared", "Widget", "AuditAsmB", "Shared", "Widget", "Ping");
            using var asmB = CreateSimplePe("AuditAsmB", "Shared", "Widget", "Ping");

            var edgeReport = LayersInspector.Read(
                [(asmA, "AuditAsmA.dll"), (asmB, "AuditAsmB.dll")],
                includeTypeCycles: true);

            Assert.IsTrue(edgeReport.Edges.Any(e => e is
            {
                SourceAssembly: "AuditAsmA",
                SourceType: "Shared.Widget",
                TargetAssembly: "AuditAsmB",
                TargetType: "Shared.Widget",
                Kind: "il-call"
            }), "Cross-assembly edge between same-named types must not be dropped as a self-edge.");
            Assert.IsEmpty(edgeReport.Cycles, "One-way cross-assembly edge must not report a cycle.");

            // 2. Acyclic DAG across assemblies sharing type name Shared.Alpha:
            //    DagA:Shared.Alpha -> DagB:Shared.Beta -> DagB:Shared.Alpha (NO cycle!).
            using var dagA = CreateCallingPe("AuditDagA", "Shared", "Alpha", "AuditDagB", "Shared", "Beta", "Step");
            using var dagB = CreateTwoTypeCallingPe("AuditDagB", "Shared", "Beta", "Step", "Alpha", "End");

            var dagReport = LayersInspector.Read(
                [(dagA, "AuditDagA.dll"), (dagB, "AuditDagB.dll")],
                includeTypeCycles: true);

            Assert.IsEmpty(dagReport.Cycles.Where(c => c.Scope == "type"),
                "Same-named types in different assemblies forming an acyclic DAG must not produce a false-positive type cycle.");

            // 3. True cross-assembly cycle between two same-named types:
            //    CycA:Shared.Mirror <-> CycB:Shared.Mirror
            using var cycA = CreateCallingPe("AuditCycA", "Shared", "Mirror", "AuditCycB", "Shared", "Mirror", "Bounce");
            using var cycB = CreateCallingPe("AuditCycB", "Shared", "Mirror", "AuditCycA", "Shared", "Mirror", "Bounce");

            var cycReport = LayersInspector.Read(
                [(cycA, "AuditCycA.dll"), (cycB, "AuditCycB.dll")],
                includeTypeCycles: true);

            var typeCycle = cycReport.Cycles.Single(c => c.Scope == "type");
            CollectionAssert.AreEqual(
                new[] { "Shared.Mirror (AuditCycA)", "Shared.Mirror (AuditCycB)" },
                typeCycle.Nodes.ToArray());
        }

        [TestMethod]
        public void Layers_CapturesGenericAttributeTypeArgs_ParamReturnGenericParamAttrs_IntraSigAndCatchType()
        {
            var report = LayersInspector.Read(
                [TestAssemblyPath],
                forbidRules: ["RefTrace.AuditFixtures.LayerDomain.*=>RefTrace.AuditFixtures.LayerInfra.*"],
                namespaceFilter: "RefTrace.AuditFixtures.LayerDomain");

            Assert.IsFalse(report.Passed);

            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.AuditFixtures.LayerDomain.GenericAttrConsumer",
                TargetType: "RefTrace.AuditFixtures.LayerInfra.GenericAttrArgType",
                Kind: "attribute"
            }), "Generic attribute type arguments must be recorded.");

            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.AuditFixtures.LayerDomain.AttrCoverageHost`1",
                TargetType: "RefTrace.AuditFixtures.LayerInfra.TypeParamMarkerAttribute",
                Kind: "attribute"
            }), "Type generic-parameter custom attributes must be recorded.");

            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.AuditFixtures.LayerDomain.AttrCoverageHost`1",
                TargetType: "RefTrace.AuditFixtures.LayerInfra.MethodParamMarkerAttribute",
                Kind: "attribute"
            }), "Method generic-parameter custom attributes must be recorded.");

            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.AuditFixtures.LayerDomain.AttrCoverageHost`1",
                TargetType: "RefTrace.AuditFixtures.LayerInfra.ParamMarkerAttribute",
                Kind: "attribute"
            }), "Method parameter custom attributes must be recorded.");

            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.AuditFixtures.LayerDomain.AttrCoverageHost`1",
                TargetType: "RefTrace.AuditFixtures.LayerInfra.ReturnMarkerAttribute",
                Kind: "attribute"
            }), "Method return-value custom attributes must be recorded.");

            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.AuditFixtures.LayerDomain.IntraSigAndCatchLeak",
                TargetType: "RefTrace.AuditFixtures.LayerInfra.IntraReturnOnly",
                Kind: "il-call"
            }), "Intra-assembly MethodDefinition call must record signature types.");

            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.AuditFixtures.LayerDomain.IntraSigAndCatchLeak",
                TargetType: "RefTrace.AuditFixtures.LayerInfra.IntraFieldOnly",
                Kind: "il-field"
            }), "Intra-assembly FieldDefinition access must record field signature types.");

            Assert.IsTrue(report.Violations.Any(v => v is
            {
                SourceType: "RefTrace.AuditFixtures.LayerDomain.IntraSigAndCatchLeak",
                TargetType: "RefTrace.AuditFixtures.LayerInfra.CatchOnlyException",
                Kind: "il-type"
            }), "Catch clause exception types in ExceptionRegions must be recorded even without a catch variable.");
        }

        [TestMethod]
        public void Layers_And_Shapes_SkipNonIlMethodsWithNonZeroRva()
        {
            using var pe1 = CreatePeWithNativeNonZeroRvaMethod();
            var layers = LayersInspector.Read([(pe1, "native-rva.dll")]);
            Assert.AreEqual(1, layers.MethodBodiesScanned);

            using var pe2 = CreatePeWithNativeNonZeroRvaMethod();
            var shapes = ShapesInspector.Read([(pe2, "native-rva.dll")]);
            Assert.AreEqual(1, shapes.MethodBodiesScanned);
        }

        [TestMethod]
        public void Shapes_SinglePass_WorksOnNonSeekableAndOffsetStreams()
        {
            var dllBytes = File.ReadAllBytes(typeof(ShapesInspector).Assembly.Location);

            using var nonSeekable = new NonSeekableReadStream(dllBytes);
            var nonSeekableReport = ShapesInspector.Read([(nonSeekable, "RefTrace.Metadata.dll")]);
            Assert.IsGreaterThan(0, nonSeekableReport.MethodBodiesScanned);

            var prefixed = new byte[16 + dllBytes.Length];
            Buffer.BlockCopy(dllBytes, 0, prefixed, 16, dllBytes.Length);
            using var offsetStream = new MemoryStream(prefixed, writable: false);
            offsetStream.Position = 16;
            var offsetReport = ShapesInspector.Read([(offsetStream, "RefTrace.Metadata.dll")]);
            Assert.AreEqual(nonSeekableReport.MethodBodiesScanned, offsetReport.MethodBodiesScanned);
        }

        [TestMethod]
        public void Shapes_DistinguishesConversionOperatorOverloadsByReturnType()
        {
            var report = ShapesInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.AuditFixtures.Shapes.Conversion*");

            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Method == "UsedIntConvHelper"),
                "Called implicit int operator helper must be reachable.");
            Assert.IsTrue(report.UnreachableMethods.Any(m => m.Method == "DeadStringConvHelper"),
                "Uncalled implicit string operator must not collide with implicit int operator.");
        }

        [TestMethod]
        public void Shapes_DetectsSelfReferentialCtorCycles_AndExcludesPrivateAndProtectedCtors()
        {
            var report = ShapesInspector.Read(
                [TestAssemblyPath],
                failOnKinds: ["ctor-cycle"],
                typeFilter: "RefTrace.AuditFixtures.Shapes.SelfCycle*");

            Assert.IsFalse(report.Passed);
            Assert.IsTrue(report.ConstructorCycles.Any(c =>
                c.Nodes.Count == 1 && c.Nodes[0] == "RefTrace.AuditFixtures.Shapes.SelfCycleDirect"),
                "Direct 1-node self-referential constructor cycle must be detected.");
            Assert.IsTrue(report.ConstructorCycles.Any(c =>
                c.Nodes.Count == 1 && c.Nodes[0] == "RefTrace.AuditFixtures.Shapes.SelfCycleViaInterface"),
                "DI-resolved 1-node self-referential constructor cycle must be detected.");
            Assert.IsFalse(report.ConstructorCycles.Any(c =>
                c.Nodes.Any(n => n.Contains("SelfCyclePrivateCopy", StringComparison.Ordinal))),
                "Private copy constructor must not be reported as a DI constructor cycle.");
            Assert.IsFalse(report.ConstructorCycles.Any(c =>
                c.Nodes.Any(n => n.Contains("SelfCycleProtectedCopy", StringComparison.Ordinal))),
                "Protected copy constructor must not be reported as a DI constructor cycle.");
            Assert.IsFalse(report.ConstructorCycles.Any(c => c.Nodes.Contains("RefTrace.AuditFixtures.Shapes.SelfCycleList")),
                "A linked list takes its own type, and the container never creates it.");
        }

        [TestMethod]
        public void Shapes_ADatabaseContextAndAnHttpClientInASingleton_AreCaptive()
        {
            var report = ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.AuditFixtures.Shapes.CapturingCache");

            Assert.AreSequenceEqual(
                ["scoped RefTrace.AuditFixtures.Shapes.CapturedContext", "transient RefTrace.AuditFixtures.Shapes.ICapturedClient"],
                report.CaptiveDependencies.Select(c => $"{c.CapturedLifetime} {c.CapturedService}").Order(StringComparer.Ordinal));
        }

        [TestMethod]
        public void Shapes_TypesThatTheFrameworkCreatesAndCalls_AreReachable()
        {
            var report = ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.AuditFixtures.Shapes.Framework*");

            Assert.AreSequenceEqual(["RefTrace.AuditFixtures.Shapes.FrameworkForgotten.InvokeAsync"], report.UnreachableMethods.Select(m => $"{m.Type}.{m.Method}"));
        }

        [TestMethod]
        public void Shapes_ATypeThatAnAttributeNames_IsCreatedByWhoeverReadsTheAttribute()
        {
            var report = ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.AuditFixtures.Shapes.Named*");

            Assert.AreSequenceEqual(["RefTrace.AuditFixtures.Shapes.NamedPage.Forgotten"], report.UnreachableMethods.Select(m => $"{m.Type}.{m.Method}"));
        }

        [TestMethod]
        public void Shapes_AConstructorThatNobodyWrote_IsAFindingOnlyWhereNobodyUsesTheClass()
        {
            var report = ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.AuditFixtures.Shapes.Written*");

            Assert.AreSequenceEqual(
                [
                    "RefTrace.AuditFixtures.Shapes.WrittenForNobody..ctor()",
                    "RefTrace.AuditFixtures.Shapes.WrittenInternal..ctor()",
                    "RefTrace.AuditFixtures.Shapes.WrittenOverload..ctor()",
                    "RefTrace.AuditFixtures.Shapes.WrittenPrivate..ctor()",
                    "RefTrace.AuditFixtures.Shapes.WrittenTwice..ctor()",
                    "RefTrace.AuditFixtures.Shapes.WrittenWork..ctor()"
                ],
                report.UnreachableMethods.Select(m => m.Signature));
        }

        [TestMethod]
        public void Shapes_AnInstanceThatNoConstructorInSightMade_ComesFromReflection()
        {
            var report = ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.AuditFixtures.Shapes.Answer*");

            Assert.AreSequenceEqual(
                [
                    "RefTrace.AuditFixtures.Shapes.AnswerNobodyReads..ctor(Int32)",
                    "RefTrace.AuditFixtures.Shapes.AnswerOnlyStatic..ctor(Int32)",
                    "RefTrace.AuditFixtures.Shapes.AnswerWrittenHere..ctor(String)"
                ],
                report.UnreachableMethods.Select(m => m.Signature));
        }

        [TestMethod]
        public void Shapes_AStaticField_RunsTheStaticConstructorOfItsClass()
        {
            var report = ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.AuditFixtures.Shapes.Single*");

            Assert.AreSequenceEqual(
                [
                    "RefTrace.AuditFixtures.Shapes.SingleForgotten..ctor()",
                    "RefTrace.AuditFixtures.Shapes.SingleForgotten.Create()"
                ],
                report.UnreachableMethods.Select(m => m.Signature));
        }

        [TestMethod]
        public void Shapes_AnUnreachableMethod_SaysWhereItStands()
        {
            var method = ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.AuditFixtures.Shapes.NamedPage")
                .UnreachableMethods.Single(m => m.Method == "Forgotten");

            Assert.IsNotNull(method.Location);
            Assert.Contains("int Forgotten()", File.ReadLines(method.Location.File).ElementAt(method.Location.Line - 1));
        }

        [TestMethod]
        public void Shapes_AKeyedService_GoesOnlyToWhoAsksForItsKey()
        {
            var report = ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.AuditFixtures.Shapes.Keyed*");

            Assert.IsEmpty(report.ConstructorCycles);
            Assert.AreSequenceEqual(["KeyedSession -> IKeyedClock (KeyedRequestClock)"],
                report.CaptiveDependencies.Select(c => string.Join(" -> ", c.Chain).Replace("RefTrace.AuditFixtures.Shapes.", "", StringComparison.Ordinal)));
        }

        [TestMethod]
        public void Shapes_DiParsing_Keyed_Factory_Instance_NoBleed_NoFalsePrefix()
        {
            var report = ShapesInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.AuditFixtures.Shapes.DiAudit*");

            // Keyed services detected and captive dependency caught.
            Assert.IsTrue(report.DiRegistrations.Any(r => r is
            {
                Lifetime: "singleton",
                ServiceType: "RefTrace.AuditFixtures.Shapes.DiAuditKeyedRoot",
                ImplementationType: "RefTrace.AuditFixtures.Shapes.DiAuditKeyedRoot"
            }));
            Assert.IsTrue(report.CaptiveDependencies.Any(c =>
                c.SingletonImplementation == "RefTrace.AuditFixtures.Shapes.DiAuditKeyedRoot"
                && c.CapturedService == "RefTrace.AuditFixtures.Shapes.IDiAuditKeyedDep"
                && c.CapturedLifetime == "scoped"),
                "AddKeyedSingleton -> AddKeyedScoped captive dependency must be detected.");

            // Unrelated prefix helper AddSingletonCacheEntry<T> must NOT be parsed as DI registration.
            Assert.IsFalse(report.DiRegistrations.Any(r =>
                r.ServiceType.Contains("DiAuditNotDiEntry", StringComparison.Ordinal)),
                "AddSingletonCacheEntry must not false-match AddSingleton.");

            // Previous LogType(typeof(DiAuditUnrelatedType)) must not bleed into AddSingleton(typeof(DiAuditSoloService)).
            Assert.IsFalse(report.DiRegistrations.Any(r =>
                r.ServiceType == "RefTrace.AuditFixtures.Shapes.DiAuditUnrelatedType"),
                "typeof() passed to an earlier unrelated call must not bleed into AddSingleton(Type).");
            Assert.IsTrue(report.DiRegistrations.Any(r => r is
            {
                Lifetime: "singleton",
                ServiceType: "RefTrace.AuditFixtures.Shapes.DiAuditSoloService",
                ImplementationType: "RefTrace.AuditFixtures.Shapes.DiAuditSoloService"
            }));

            // Single-type-arg factory and instance overloads must not be misrecorded as (Service, Service).
            Assert.IsTrue(report.DiRegistrations.Any(r => r is
            {
                Lifetime: "scoped",
                ServiceType: "RefTrace.AuditFixtures.Shapes.IDiAuditFactoryScoped",
                ImplementationType: "<factory>"
            }));
            Assert.IsTrue(report.DiRegistrations.Any(r => r is
            {
                Lifetime: "singleton",
                ServiceType: "RefTrace.AuditFixtures.Shapes.DiAuditPrebuiltInstance",
                ImplementationType: "<instance>"
            }));
            Assert.IsTrue(report.DiRegistrations.Any(r => r is
            {
                Lifetime: "singleton",
                ServiceType: "RefTrace.AuditFixtures.Shapes.IDiAuditTypeofFactory",
                ImplementationType: "<factory>"
            }));
            Assert.IsTrue(report.DiRegistrations.Any(r => r is
            {
                Lifetime: "singleton",
                ServiceType: "RefTrace.AuditFixtures.Shapes.IDiAuditTypeofInstance",
                ImplementationType: "<instance>"
            }));

            // Prebuilt instance singleton must NOT be flagged as captive via its constructor,
            // while DI-constructed singleton depending on factory-registered scoped service IS flagged.
            Assert.IsFalse(report.CaptiveDependencies.Any(c =>
                c.SingletonImplementation == "RefTrace.AuditFixtures.Shapes.DiAuditPrebuiltInstance"),
                "Prebuilt instance registration must not walk constructor for captive dependencies.");
            Assert.IsTrue(report.CaptiveDependencies.Any(c =>
                c.SingletonImplementation == "RefTrace.AuditFixtures.Shapes.DiAuditFactoryConsumer"
                && c.CapturedService == "RefTrace.AuditFixtures.Shapes.IDiAuditFactoryScoped"
                && c.CapturedLifetime == "scoped"),
                "Singleton depending on factory-registered scoped service must still be caught as captive.");
        }

        [TestMethod]
        public void Shapes_GateCallTracking_HandlesHelperArgs_Locals_Branches_AndPreventsBleed()
        {
            var report = ShapesInspector.Read(
                [TestAssemblyPath],
                gateCallPatterns: ["RefTrace.AuditFixtures.Shapes.AuditGateApi.*"],
                typeFilter: "RefTrace.AuditFixtures.Shapes.AuditGateCaller");

            var keys = report.Gates.Select(g => g.Key).ToArray();
            Assert.Contains("flag-with-helper", keys);
            Assert.Contains("flag-with-ternary", keys);
            Assert.Contains("flag-from-local", keys);
            Assert.Contains("primary-key", keys);
            Assert.DoesNotContain("fallback-default", keys);
            Assert.DoesNotContain("MUST_NOT_BLEED_LOCAL", keys);
            Assert.DoesNotContain("MUST_NOT_BLEED_LOG", keys);
        }

        [TestMethod]
        public void Shapes_GenericOverrides_MultiDimArrays_AndNestedGenerics()
        {
            var report = ShapesInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.AuditFixtures.Shapes.AuditMultiDim*");

            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Method == "UsedMultiDimHelper"),
                "Generic interface override taking T[,] must reach concrete int[,] implementation helper.");
            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Method == "UsedNestedGenericHelper"),
                "Generic interface override taking Outer<T>.Inner<U> must reach concrete implementation helper.");
            Assert.IsTrue(report.UnreachableMethods.Any(m => m.Method == "DeadMismatchedRankHelper"),
                "Uncalled T[] overload must remain unreachable and not collide with T[,] override.");
        }

        [TestMethod]
        public void Shapes_DecoratorDetection_IgnoresBaseCallsAndStaticCalls()
        {
            var report = ShapesInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.AuditFixtures.Shapes.AuditDeco*");

            Assert.IsFalse(report.Decorators.Any(d => d.Type == "RefTrace.AuditFixtures.Shapes.AuditDecoBaseCallOnly"),
                "Calling base.Handle() and Base.StaticOp() while storing an unused base-typed field must not be reported as a decorator.");
            Assert.IsTrue(report.Decorators.Any(d => d is
            {
                Type: "RefTrace.AuditFixtures.Shapes.AuditDecoRealWrapper",
                Kind: "decorator"
            }));
        }

        [TestMethod]
        public void Shapes_MultiAssemblyTypeCollisions_IsolateRegisteredImplementations()
        {
            using var asmOne = CreateRegisteredWorkerPe("MultiAsmOne", includeRegistration: true);
            using var asmTwo = CreateRegisteredWorkerPe("MultiAsmTwo", includeRegistration: false);

            var report = ShapesInspector.Read([(asmOne, "MultiAsmOne.dll"), (asmTwo, "MultiAsmTwo.dll")]);

            Assert.IsFalse(report.UnreachableMethods.Any(m => m.Assembly == "MultiAsmOne" && m.Method == "Work"),
                "DI-registered Shared.Worker in MultiAsmOne must be reachable.");
            Assert.IsTrue(report.UnreachableMethods.Any(m => m.Assembly == "MultiAsmTwo" && m.Method == "Work"),
                "Unregistered internal Shared.Worker in MultiAsmTwo must not become reachable via MultiAsmOne's registration.");
        }

        [TestMethod]
        public void GlobMatcher_TreatsGenericAngleBracketsAsLiterals()
        {
            // A typeFilter containing literal '<' and '>' must match exact closed generic names and NOT treat '<'/'>' as wildcards.
            var exactMatch = ShapesInspector.Read(
                [TestAssemblyPath],
                typeFilter: "RefTrace.AuditFixtures.Shapes.AuditGlobGeneric`1");
            Assert.IsGreaterThan(0, exactMatch.TypesScanned);

            // Literal '<' and '>' are no DOS wildcards that would match AuditGlobXLiteralY. So nothing has this name, and that is an error.
            Assert.ThrowsExactly<InspectionException>(() => ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.AuditFixtures.Shapes.AuditGlob<Literal>"));
            Assert.IsTrue(
                ShapesInspector.Read([TestAssemblyPath], typeFilter: "RefTrace.AuditFixtures.Shapes.AuditGlobXLiteralY")
                    .UnreachableMethods.Any(m => m.Method == "DeadGlobTarget"),
                "Sanity check: AuditGlobXLiteralY.DeadGlobTarget exists and is unreachable.");
        }

        [TestMethod]
        public void AssemblyUsage_HandlesGenericBaseConditionalAttributes_AndMalformedPackageStream()
        {
            var meta = AssemblyUsageInspector.TryReadPackageAssembly(TestAssemblyPath);
            Assert.IsNotNull(meta);
            var attr = meta.ConditionalAttributes.Single(a => a.SimpleName == "AuditDerivedGenericConditionalAttribute");
            CollectionAssert.AreEqual(new[] { "AUDIT_GENERIC_COND" }, attr.Conditions.ToArray());

            using var garbage = new MemoryStream([1, 2, 3, 4, 5, 6, 7, 8]);
            var ex = Assert.ThrowsExactly<InspectionException>(() => AssemblyUsageInspector.ReadPackageAssembly(garbage));
            Assert.AreEqual("unsupported-artifact", ex.Code);
        }

        private sealed class NonSeekableReadStream(byte[] data) : Stream
        {
            private int _offset;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                var remaining = data.Length - _offset;
                if (remaining <= 0) return 0;
                var toCopy = Math.Min(count, remaining);
                Buffer.BlockCopy(data, _offset, buffer, offset, toCopy);
                _offset += toCopy;
                return toCopy;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private static MemoryStream CreateSimplePe(string asmName, string ns, string typeName, string methodName)
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString(asmName + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
            metadata.AddAssembly(metadata.GetOrAddString(asmName), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0), default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString(ns), metadata.GetOrAddString(typeName),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var bodies = new BlobBuilder();
            var encoder = new MethodBodyStreamEncoder(bodies);
            var il = new InstructionEncoder(new BlobBuilder());
            il.OpCode(ILOpCode.Ret);
            var offset = encoder.AddMethodBody(il);
            var sig = metadata.GetOrAddBlob(new byte[] { 0, 0, 1 });
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString(methodName), sig, offset, MetadataTokens.ParameterHandle(1));

            var output = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
                new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
            return new(output.ToArray());
        }

        private static MemoryStream CreateCallingPe(
            string asmName, string srcNs, string srcType,
            string tgtAsm, string tgtNs, string tgtType, string tgtMethod)
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString(asmName + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
            metadata.AddAssembly(metadata.GetOrAddString(asmName), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0), default, default, 0, default);
            var targetAsmRef = metadata.AddAssemblyReference(metadata.GetOrAddString(tgtAsm), new Version(1, 0, 0, 0), default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString(srcNs), metadata.GetOrAddString(srcType),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var targetTypeRef = metadata.AddTypeReference(targetAsmRef, metadata.GetOrAddString(tgtNs), metadata.GetOrAddString(tgtType));
            var sig = metadata.GetOrAddBlob(new byte[] { 0, 0, 1 });
            var targetMethodRef = metadata.AddMemberReference(targetTypeRef, metadata.GetOrAddString(tgtMethod), sig);

            var il = new InstructionEncoder(new BlobBuilder());
            il.Call(targetMethodRef);
            il.OpCode(ILOpCode.Ret);

            var bodies = new BlobBuilder();
            var offset = new MethodBodyStreamEncoder(bodies).AddMethodBody(il);
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("Invoke"), sig, offset, MetadataTokens.ParameterHandle(1));

            var output = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
                new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
            return new(output.ToArray());
        }

        private static MemoryStream CreateTwoTypeCallingPe(
            string asmName, string ns, string callerType, string callerMethod, string calleeType, string calleeMethod)
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString(asmName + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
            metadata.AddAssembly(metadata.GetOrAddString(asmName), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0), default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString(ns), metadata.GetOrAddString(callerType),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString(ns), metadata.GetOrAddString(calleeType),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(2));

            var sig = metadata.GetOrAddBlob(new byte[] { 0, 0, 1 });
            var bodies = new BlobBuilder();
            var encoder = new MethodBodyStreamEncoder(bodies);

            var callerIl = new InstructionEncoder(new BlobBuilder());
            callerIl.Call(MetadataTokens.MethodDefinitionHandle(2));
            callerIl.OpCode(ILOpCode.Ret);
            var callerOffset = encoder.AddMethodBody(callerIl);

            var calleeIl = new InstructionEncoder(new BlobBuilder());
            calleeIl.OpCode(ILOpCode.Ret);
            var calleeOffset = encoder.AddMethodBody(calleeIl);

            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString(callerMethod), sig, callerOffset, MetadataTokens.ParameterHandle(1));
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString(calleeMethod), sig, calleeOffset, MetadataTokens.ParameterHandle(1));

            var output = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
                new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
            return new(output.ToArray());
        }

        private static MemoryStream CreatePeWithNativeNonZeroRvaMethod()
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("NativeRva.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("NativeRva"), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0), default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("NativeFixture"), metadata.GetOrAddString("Mixed"),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var bodies = new BlobBuilder();
            var encoder = new MethodBodyStreamEncoder(bodies);
            var il = new InstructionEncoder(new BlobBuilder());
            il.OpCode(ILOpCode.Ret);
            var managedOffset = encoder.AddMethodBody(il);

            // Place malformed non-IL bytes at a non-zero offset for the Native method.
            var nativeOffset = bodies.Count;
            bodies.WriteUInt32(0xFFFFFFFF);
            bodies.WriteUInt32(0xDEADBEEF);

            var sig = metadata.GetOrAddBlob(new byte[] { 0, 0, 1 });
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("ManagedEntry"), sig, managedOffset, MetadataTokens.ParameterHandle(1));
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.Native,
                metadata.GetOrAddString("NativeEntry"), sig, nativeOffset, MetadataTokens.ParameterHandle(1));

            var output = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
                new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
            return new(output.ToArray());
        }

        private static MemoryStream CreateRegisteredWorkerPe(string asmName, bool includeRegistration)
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString(asmName + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
            metadata.AddAssembly(metadata.GetOrAddString(asmName), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0), default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));

            // Internal Shared.Worker with .ctor calling private static Work().
            var workerType = metadata.AddTypeDefinition(TypeAttributes.NotPublic, metadata.GetOrAddString("Shared"), metadata.GetOrAddString("Worker"),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var bodies = new BlobBuilder();
            var encoder = new MethodBodyStreamEncoder(bodies);

            var ctorIl = new InstructionEncoder(new BlobBuilder());
            ctorIl.Call(MetadataTokens.MethodDefinitionHandle(2));
            ctorIl.OpCode(ILOpCode.Ret);
            var ctorOffset = encoder.AddMethodBody(ctorIl);

            var workIl = new InstructionEncoder(new BlobBuilder());
            workIl.OpCode(ILOpCode.Ret);
            var workOffset = encoder.AddMethodBody(workIl);

            var instanceVoidSig = metadata.GetOrAddBlob(new byte[] { 0x20, 0, 1 });
            var staticVoidSig = metadata.GetOrAddBlob(new byte[] { 0x00, 0, 1 });
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                MethodImplAttributes.IL, metadata.GetOrAddString(".ctor"), instanceVoidSig, ctorOffset, MetadataTokens.ParameterHandle(1));
            metadata.AddMethodDefinition(MethodAttributes.Private | MethodAttributes.Static,
                MethodImplAttributes.IL, metadata.GetOrAddString("Work"), staticVoidSig, workOffset, MetadataTokens.ParameterHandle(1));

            if (includeRegistration)
            {
                metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Shared"), metadata.GetOrAddString("Bootstrap"),
                    objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(3));

                var genericMethodSig = new BlobBuilder();
                new BlobEncoder(genericMethodSig).MethodSignature(genericParameterCount: 1).Parameters(0, r => r.Void(), _ => { });
                var addSingletonDef = metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static,
                    MethodImplAttributes.IL, metadata.GetOrAddString("AddSingleton"), metadata.GetOrAddBlob(genericMethodSig),
                    workOffset, MetadataTokens.ParameterHandle(1));
                metadata.AddGenericParameter(addSingletonDef, GenericParameterAttributes.None, metadata.GetOrAddString("T"), 0);

                var methodSpecSig = new BlobBuilder();
                new BlobEncoder(methodSpecSig).MethodSpecificationSignature(1).AddArgument().Type(workerType, isValueType: false);
                var addSingletonSpec = metadata.AddMethodSpecification(addSingletonDef, metadata.GetOrAddBlob(methodSpecSig));

                var regIl = new InstructionEncoder(new BlobBuilder());
                regIl.Call(addSingletonSpec);
                regIl.OpCode(ILOpCode.Ret);
                var regOffset = encoder.AddMethodBody(regIl);
                metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                    metadata.GetOrAddString("Register"), staticVoidSig, regOffset, MetadataTokens.ParameterHandle(1));
            }

            var output = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
                new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
            return new(output.ToArray());
        }
    }
}

namespace RefTrace.AuditFixtures.LayerInfra
{
    public sealed class GenericAttrArgType;

    [AttributeUsage(AttributeTargets.All)]
    public sealed class GenericTagAttribute<T> : Attribute;

    [AttributeUsage(AttributeTargets.GenericParameter)]
    public sealed class TypeParamMarkerAttribute : Attribute;

    [AttributeUsage(AttributeTargets.GenericParameter)]
    public sealed class MethodParamMarkerAttribute : Attribute;

    [AttributeUsage(AttributeTargets.Parameter)]
    public sealed class ParamMarkerAttribute : Attribute;

    [AttributeUsage(AttributeTargets.ReturnValue)]
    public sealed class ReturnMarkerAttribute : Attribute;

    public sealed class IntraReturnOnly;
    public sealed class IntraFieldOnly;

    public sealed class CatchOnlyException : Exception;
}

namespace RefTrace.AuditFixtures.LayerShared
{
    using LayerInfra;

    public static class IntraHelpers
    {
        public static readonly IntraFieldOnly? Held;
        public static IntraReturnOnly Make() => new();
        public static void Ping() { }
    }
}

namespace RefTrace.AuditFixtures.LayerDomain
{
    using LayerInfra;
    using LayerShared;

    [GenericTag<GenericAttrArgType>]
    public sealed class GenericAttrConsumer;

    public sealed class AttrCoverageHost<[TypeParamMarker] T>
    {
        [return: ReturnMarker]
        public static int Run<[MethodParamMarker] U>([ParamMarker] int value) => value;
    }

    public static class IntraSigAndCatchLeak
    {
        public static int CallIntraReturn() => IntraHelpers.Make().GetHashCode();
        public static bool ReadIntraField() => IntraHelpers.Held is not null;

        public static void EmptyCatch()
        {
            try
            {
                IntraHelpers.Ping();
            }
            catch (CatchOnlyException)
            {
            }
        }
    }
}

namespace RefTrace.AuditFixtures.Shapes
{
    internal sealed class ConversionHolder
    {
        public static implicit operator int(ConversionHolder holder) => UsedIntConvHelper(holder);
        public static implicit operator string(ConversionHolder holder) => DeadStringConvHelper(holder);
        private static int UsedIntConvHelper(ConversionHolder holder) => holder.GetHashCode();
        private static string DeadStringConvHelper(ConversionHolder holder) => holder.ToString() ?? "";
    }

    public static class ConversionCaller
    {
        public static int Run()
        {
            var holder = new ConversionHolder();
            int value = holder;
            return value;
        }
    }

    public sealed class SelfCycleDirect(SelfCycleDirect self)
    {
        public SelfCycleDirect Self { get; } = self;
    }

    public sealed class SelfCycleList(SelfCycleList? next)
    {
        public SelfCycleList? Next { get; } = next;
    }

    // ASP.NET Core calls InvokeAsync by its name.
    internal sealed class FrameworkMiddleware<T>(T value)
    {
        public Task InvokeAsync() => Task.FromResult(value);
    }

    internal sealed class FrameworkForgotten(string name)
    {
        public Task InvokeAsync() => Task.FromResult(name);
    }

    // Razor compiles a view to an internal class and names it in [assembly: RazorCompiledItem(typeof(Page), …)]. ASP.NET Core
    // reads that, creates the page and runs it, and no IL calls Model, which Razor writes into every page.
    [AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
    public sealed class NamesATypeAttribute(Type type, string kind) : Attribute
    {
        public Type Type { get; } = type;

        public string Kind { get; } = kind;
    }

    internal abstract class RunBase
    {
        public abstract int Run();
    }

    internal sealed class NamedPage : RunBase
    {
        private readonly string _kind = "page";

        public string Model => Upper(_kind);

        public override int Run() => Written();

        internal static int Written() => 1;

        internal static string Upper(string kind) => kind.ToUpperInvariant();

        internal static int Forgotten() => 2;
    }

    internal sealed class NamedConverter : RunBase
    {
        public override int Run() => Read();

        internal static int Read() => 3;
    }

    public static class NamedConverterHost
    {
        [NamesAType(typeof(NamedConverter), "converter")]
        public static int Value { get; set; }
    }

    internal sealed class WrittenNowhere
    {
        public static int Live() => 1;
    }

    internal sealed class WrittenField
    {
        private readonly List<int> _items = [1, 2, 3];

        public static int Live() => 2;

        public override string ToString() => string.Join(',', _items);
    }

    internal sealed class WrittenForNobody : IComparer<int>
    {
        public int Compare(int x, int y) => y - x;
    }

    internal abstract class WrittenBase
    {
        public static int Live() => 3;
    }

    internal sealed class WrittenPrivate
    {
        private WrittenPrivate()
        {
        }

        public static int Live() => 4;
    }

    internal sealed class WrittenInternal
    {
        internal WrittenInternal()
        {
        }

        public static int Live() => 5;
    }

    internal sealed class WrittenWork
    {
        public WrittenWork() => Live();

        public static int Live() => 6;
    }

    internal sealed class WrittenOverload(int value)
    {
        public WrittenOverload() : this(0)
        {
        }

        public int Value { get; } = value;
    }

    internal sealed class WrittenTwice
    {
        public WrittenTwice()
        {
        }

        public WrittenTwice(int value) => Value = value;

        public int Value { get; }
    }

    public static class WrittenHost
    {
        public static int Use() => WrittenNowhere.Live() + WrittenField.Live() + WrittenBase.Live() + WrittenPrivate.Live()
            + WrittenInternal.Live() + WrittenWork.Live() + new WrittenOverload(7).Value + new WrittenTwice(8).Value;
    }

    internal sealed class SingleComparer : IComparer<int>
    {
        public static readonly SingleComparer Instance = Create();

        public int Compare(int x, int y) => y - x;

        internal static SingleComparer Create() => new();
    }

    internal sealed class SingleForgotten : IComparer<int>
    {
        public static readonly SingleForgotten Instance = Create();

        public int Compare(int x, int y) => x - y;

        internal static SingleForgotten Create() => new();
    }

    public static class SingleHost
    {
        public static void Use(List<int> items) => items.Sort(SingleComparer.Instance);
    }

    // JSON, Entity Framework and Dapper create these, and the code only reads them.
    internal sealed record AnswerFromOutside(string Text, AnswerPart Part);

    internal sealed class AnswerPart(int count)
    {
        public int Count { get; } = Positive(count);

        internal static int Positive(int count) => Math.Max(0, count);
    }

    internal sealed class AnswerWrittenHere
    {
        public AnswerWrittenHere(int count) => Count = count;

        public AnswerWrittenHere(string count) => Count = count.Length;

        public int Count { get; }
    }

    internal sealed class AnswerNobodyReads(int count)
    {
        public override string ToString() => count.ToString(CultureInfo.InvariantCulture);
    }

    // Its ToString calls Text on itself, and that is no instance that somebody has.
    internal sealed class AnswerOnlyStatic(int count)
    {
        public static int Live() => 1;

        public override string ToString() => Text();

        internal string Text() => count.ToString(CultureInfo.InvariantCulture);
    }

    public static class AnswerHost
    {
        public static int Use(string json) => AnswerOnlyStatic.Live() + JsonSerializer.Deserialize<AnswerFromOutside>(json)!.Part.Count + new AnswerWrittenHere(1).Count;
    }

    public static class FrameworkBootstrapper
    {
        public static Type Use() => UseMiddleware<FrameworkMiddleware<string>>();

        public static object Forgotten() => new FrameworkForgotten("");

        private static Type UseMiddleware<T>() => typeof(T);
    }

    public interface ISelfCycleContract
    {
        int Value { get; }
    }

    public sealed class SelfCycleViaInterface(ISelfCycleContract self) : ISelfCycleContract
    {
        public int Value => self.Value;
    }

    public sealed class SelfCyclePrivateCopy
    {
        private SelfCyclePrivateCopy(SelfCyclePrivateCopy? other)
        {
            Peer = other;
        }

        public SelfCyclePrivateCopy? Peer { get; }
        public static SelfCyclePrivateCopy Create() => new(null);
    }

    public class SelfCycleProtectedCopy
    {
        protected SelfCycleProtectedCopy(SelfCycleProtectedCopy? other)
        {
            Peer = other;
        }

        public SelfCycleProtectedCopy? Peer { get; }
    }

    public static class SelfCycleBootstrapper
    {
        public static ((Type, Type), Type) Register()
            => (DiAuditContainer.AddSingleton<ISelfCycleContract, SelfCycleViaInterface>(), DiAuditContainer.AddSingleton<SelfCycleDirect>());
    }

    public static class DiAuditContainer
    {
        public static (Type, Type) AddSingleton<TService, TImpl>() => (typeof(TService), typeof(TImpl));
        public static Type AddSingleton<TImpl>() => typeof(TImpl);
        public static Type AddSingleton<TService>(TService instance) => typeof(TService);
        public static Type AddSingleton<TService>(Func<object, TService> factory) => typeof(TService);
        public static Type AddSingleton(Type serviceType) => serviceType;
        public static Type AddSingleton(Type serviceType, object instance) => serviceType;
        public static Type AddSingleton(Type serviceType, Func<object, object> factory) => serviceType;
        public static Type AddKeyedSingleton<TImpl>(object key) => typeof(TImpl);
        public static (Type, Type) AddKeyedSingleton<TService, TImpl>(object key) => (typeof(TService), typeof(TImpl));
        public static (Type, Type) AddKeyedScoped<TService, TImpl>(object key) => (typeof(TService), typeof(TImpl));
        public static Type AddScoped<TService>(Func<object, TService> factory) => typeof(TService);
        public static Type AddSingletonCacheEntry<T>() => typeof(T);
        public static Type AddDbContext<TContext>() => typeof(TContext);
        public static (Type, Type) AddHttpClient<TClient, TImpl>() => (typeof(TClient), typeof(TImpl));
        public static int LogType(Type t) => t.Name.Length;
    }

    public sealed class CapturedContext;

    public interface ICapturedClient;

    public sealed class CapturedClient : ICapturedClient;

    // Lives as long as the program, and with it one database context and one HTTP client.
    public sealed class CapturingCache(CapturedContext context, ICapturedClient client)
    {
        public (object, object) Held { get; } = (context, client);
    }

    public static class CapturingBootstrapper
    {
        public static (Type, (Type, Type), Type) Register()
            => (DiAuditContainer.AddDbContext<CapturedContext>(), DiAuditContainer.AddHttpClient<ICapturedClient, CapturedClient>(), DiAuditContainer.AddSingleton<CapturingCache>());
    }

    public interface IKeyedStore;

    public sealed class KeyedSqlStore : IKeyedStore;

    // A cache in front of the store with the key "sql". It is registered without a key and with another one, and never gets itself.
    public sealed class KeyedCachingStore([FromKeyedServices("sql")] IKeyedStore inner) : IKeyedStore
    {
        public IKeyedStore Inner { get; } = inner;
    }

    public interface IKeyedClock;

    public sealed class KeyedSystemClock : IKeyedClock;

    public sealed class KeyedRequestClock : IKeyedClock;

    public sealed class KeyedReport(IKeyedClock clock)
    {
        public IKeyedClock Clock { get; } = clock;
    }

    public sealed class KeyedSession([FromKeyedServices("request")] IKeyedClock clock)
    {
        public IKeyedClock Clock { get; } = clock;
    }

    // Each of these is asked for by another key than its own, or by none, so the container hands out neither.
    public sealed class KeyedFolder([FromKeyedServices("root")] KeyedFile file)
    {
        public KeyedFile File { get; } = file;
    }

    public sealed class KeyedFile(KeyedFolder folder)
    {
        public KeyedFolder Folder { get; } = folder;
    }

    public sealed class KeyedConnection([FromKeyedServices("request")] IKeyedClock clock)
    {
        public IKeyedClock Clock { get; } = clock;
    }

    public sealed class KeyedReader(KeyedConnection connection)
    {
        public KeyedConnection Connection { get; } = connection;
    }

    public static class KeyedBootstrapper
    {
        public static object Register() => (
            DiAuditContainer.AddSingleton<KeyedFolder>(), DiAuditContainer.AddSingleton<KeyedFile>(),
            DiAuditContainer.AddKeyedScoped<KeyedConnection, KeyedConnection>("db"), DiAuditContainer.AddSingleton<KeyedReader>(),
            DiAuditContainer.AddKeyedSingleton<IKeyedStore, KeyedSqlStore>("sql"), DiAuditContainer.AddSingleton<IKeyedStore, KeyedCachingStore>(),
            DiAuditContainer.AddKeyedSingleton<IKeyedStore, KeyedCachingStore>("cached"),
            DiAuditContainer.AddSingleton<IKeyedClock, KeyedSystemClock>(), DiAuditContainer.AddKeyedScoped<IKeyedClock, KeyedRequestClock>("request"),
            DiAuditContainer.AddSingleton<KeyedReport>(), DiAuditContainer.AddSingleton<KeyedSession>());
    }

    public interface IDiAuditKeyedDep
    {
        int Read();
    }

    public sealed class DiAuditKeyedDep : IDiAuditKeyedDep
    {
        public int Read() => 1;
    }

    public sealed class DiAuditKeyedRoot([FromKeyedServices("k")] IDiAuditKeyedDep dep)
    {
        public int Run() => dep.Read();
    }

    public sealed class DiAuditNotDiEntry;
    public sealed class DiAuditUnrelatedType;
    public sealed class DiAuditSoloService;

    public interface IDiAuditFactoryScoped
    {
        int Value { get; }
    }

    public sealed class DiAuditPrebuiltInstance(IDiAuditFactoryScoped scoped)
    {
        public int Read() => scoped.Value;
    }

    public sealed class DiAuditFactoryConsumer(IDiAuditFactoryScoped scoped)
    {
        public int Read() => scoped.Value;
    }

    public interface IDiAuditTypeofFactory;
    public interface IDiAuditTypeofInstance;

    public static class DiAuditBootstrapper
    {
        public static object Register(DiAuditPrebuiltInstance instance)
        {
            _ = DiAuditContainer.LogType(typeof(DiAuditUnrelatedType));
            var solo = DiAuditContainer.AddSingleton(typeof(DiAuditSoloService));
            return (
                solo,
                DiAuditContainer.AddKeyedSingleton<DiAuditKeyedRoot>("k"),
                DiAuditContainer.AddKeyedScoped<IDiAuditKeyedDep, DiAuditKeyedDep>("k"),
                DiAuditContainer.AddSingletonCacheEntry<DiAuditNotDiEntry>(),
                DiAuditContainer.AddScoped<IDiAuditFactoryScoped>(_ => throw new NotSupportedException()),
                DiAuditContainer.AddSingleton(instance),
                DiAuditContainer.AddSingleton<DiAuditFactoryConsumer>(),
                DiAuditContainer.AddSingleton(typeof(IDiAuditTypeofFactory), _ => new object()),
                DiAuditContainer.AddSingleton(typeof(IDiAuditTypeofInstance), new object())
            );
        }
    }

    public static class AuditGateApi
    {
        public static bool IsEnabled(string flag, int context) => flag.Length + context > 0;
        public static string GetTwoStrings(string key, string fallback) => key.Length > 0 ? key : fallback;
    }

    public static class AuditGateCaller
    {
        private static int BuildContext() => 7;
        private static void LogString(string message) => _ = message.Length;

        public static bool Evaluate(bool cond, string dynamicFlag)
        {
            var a = AuditGateApi.IsEnabled("flag-with-helper", BuildContext());
            var b = AuditGateApi.IsEnabled("flag-with-ternary", cond ? 1 : 2);
            var localKey = "flag-from-local";
            var c = AuditGateApi.IsEnabled(localKey, 0);
            var d = AuditGateApi.GetTwoStrings("primary-key", "fallback-default").Length > 0;

            var unrelated = "MUST_NOT_BLEED_LOCAL";
            _ = unrelated.Length;
            var e = AuditGateApi.IsEnabled(dynamicFlag, 0);

            LogString("MUST_NOT_BLEED_LOG");
            var f = AuditGateApi.IsEnabled(dynamicFlag, 1);
            return a || b || c || d || e || f;
        }
    }

    public sealed class AuditMultiDimOuter<T>
    {
        public sealed class Inner<U>(T first, U second)
        {
            public T First { get; } = first;
            public U Second { get; } = second;
        }
    }

    public interface IAuditMultiDimHandler<T>
    {
        int Handle(T[,] grid, T tail);
        int HandleNested(AuditMultiDimOuter<T>.Inner<string> nested);
    }

    internal sealed class AuditMultiDimIntHandler : IAuditMultiDimHandler<int>
    {
        public int Handle(int[,] grid, int tail) => UsedMultiDimHelper(grid.Length + tail);
        public int HandleNested(AuditMultiDimOuter<int>.Inner<string> nested) => UsedNestedGenericHelper(nested.First + nested.Second.Length);
        internal static int UncalledRankOne(int[] values) => DeadMismatchedRankHelper(values.Length);
        private static int UsedMultiDimHelper(int total) => total + 1;
        private static int UsedNestedGenericHelper(int total) => total + 2;
        private static int DeadMismatchedRankHelper(int total) => total + 3;
    }

    public static class AuditMultiDimCaller
    {
        public static int Run(IAuditMultiDimHandler<int> handler)
            => handler.Handle(new int[1, 1], 1) + handler.HandleNested(new(2, "ok"));
    }

    internal sealed class AuditGlobGeneric<T>(T value)
    {
        public T Value { get; } = value;
    }

    internal static class AuditGlobXLiteralY
    {
        internal static int DeadGlobTarget() => 9;
    }

    public class AuditDecoBase
    {
        public virtual int Handle(int x) => x + 1;
        public static int StaticOp(int x) => x * 2;
    }

    public sealed class AuditDecoBaseCallOnly(AuditDecoBase? peer) : AuditDecoBase
    {
        private readonly AuditDecoBase? _peer = peer;
        public AuditDecoBase? Peer => _peer;
        public override int Handle(int x) => base.Handle(StaticOp(x));
    }

    public sealed class AuditDecoRealWrapper(AuditDecoBase inner) : AuditDecoBase
    {
        private readonly AuditDecoBase _inner = inner;
        public override int Handle(int x) => _inner.Handle(x) + 1;
    }

    [Conditional("AUDIT_GENERIC_COND")]
    public abstract class AuditGenericConditionalBaseAttribute<T> : Attribute;

    public sealed class AuditDerivedGenericConditionalAttribute : AuditGenericConditionalBaseAttribute<int>;
}
