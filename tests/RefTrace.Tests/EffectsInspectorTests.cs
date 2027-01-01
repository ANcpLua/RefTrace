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
                new() { Types = ["RefTrace.EffectFixtures.PureMath"], Forbidden = ["filesystem", "network", "non-determinism", "mutable-static", "sync-over-async"] });

            Assert.IsTrue(report.Passed);
            var add = report.Methods.Single(m => m.Method == "Add");
            Assert.IsTrue(add.PureInScannedAssemblies);
            Assert.IsEmpty(add.Findings);

            var modelReport = EffectsInspector.Read([typeof(GraphQueries).Assembly.Location],
                new() { Types = ["RefTrace.Core.GraphQueries"], Forbidden = ["mutable-static"] });
            Assert.IsTrue(modelReport.Passed, "Roslyn <>O method-group delegate caches must not be reported as mutable-static.");
        }

        [TestMethod]
        public void Read_PropagatesTransitiveEffectsWithShortestWitnessPath()
        {
            var report = EffectsInspector.Read(
                [TestAssemblyPath],
                new() { Types = ["RefTrace.EffectFixtures.Pipeline"], Forbidden = ["filesystem", "non-determinism"] });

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
                new() { Types = ["RefTrace.EffectFixtures.Pipeline"], Method = "Entry", Forbidden = ["filesystem"], DirectOnly = true });
            Assert.IsTrue(directOnly.Passed);
        }

        [TestMethod]
        public void Read_DetectsMutableStaticLockingSyncOverAsyncAsyncVoidUnsafeAndClosureEffects()
        {
            var report = EffectsInspector.Read(
                [TestAssemblyPath],
                new() { Types = ["RefTrace.EffectFixtures.Hazards"] });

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
            var runtimeAsyncReport = EffectsInspector.Read([(runtimeAsyncVoidPe, "runtime-async-void.dll")], new() { Forbidden = ["async-void"] });
            Assert.IsFalse(runtimeAsyncReport.Passed);
            Assert.IsTrue(runtimeAsyncReport.Methods.Single(m => m.Method == "FireAndForget").DirectCategories.Contains("async-void"));

            using var stateMachineAsyncVoidPe = CreateAsyncVoidPe(runtimeAsync: false);
            var stateMachineReport = EffectsInspector.Read([(stateMachineAsyncVoidPe, "sm-async-void.dll")], new() { Forbidden = ["async-void"] });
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

        // A loop that carries a Version or a Uri on the evaluation stack, which C# does not emit: the type of that
        // value has to settle.
        [TestMethod]
        [Timeout(20_000, CooperativeCancellation = false)]
        public void Read_SettlesALoopThatCarriesTwoTypes()
        {
            using var pe = CreateLoopPe();
            var report = EffectsInspector.Read([(pe, "loop.dll")], new() { Method = "Carry" });
            Assert.IsTrue(report.Methods.Single().PureInScannedAssemblies);
        }

        [TestMethod]
        public void Read_FlagsFunctionPointerSignatureAndCalliIndependentlyAsUnsafe()
        {
            using var calliOnly = CreateCalliOnlyPe();
            var calliReport = EffectsInspector.Read([(calliOnly, "calli.dll")], new() { Method = "InvokeCalliOnly", Pure = true });
            var calliMethod = calliReport.Methods.Single();
            Assert.IsFalse(calliMethod.PureInScannedAssemblies);
            Assert.IsFalse(calliReport.Passed);
            Assert.IsTrue(calliMethod.Findings.Any(e => e.Category == "unsafe"));

            using var sigOnly = CreateFunctionPointerSignatureOnlyPe();
            var sigReport = EffectsInspector.Read([(sigOnly, "fnptrsig.dll")], new() { Method = "SignatureOnly", Pure = true });
            var sigMethod = sigReport.Methods.Single();
            Assert.IsFalse(sigMethod.PureInScannedAssemblies);
            Assert.IsFalse(sigReport.Passed);
            Assert.IsTrue(sigMethod.Findings.Any(e => e.Category == "unsafe"));

            using var localOnly = CreateFunctionPointerLocalOnlyPe();
            var localReport = EffectsInspector.Read([(localOnly, "fnptrlocal.dll")], new() { Method = "LocalOnly", Pure = true });
            var localMethod = localReport.Methods.Single();
            Assert.IsFalse(localMethod.PureInScannedAssemblies);
            Assert.IsFalse(localReport.Passed);
            Assert.IsTrue(localMethod.Findings.Any(e => e.Category == "unsafe"));
        }

        [TestMethod]
        public void Read_FlagsNullAndConditionalNullFormatProviderOnStringFormatAndAppendFormat()
        {
            var numberFormat = EffectsInspector.Read([TestAssemblyPath],
                new() { Types = ["RefTrace.EffectFixtures.Hazards"], Method = "FormatNumberWithNullProvider", Pure = true });
            Assert.IsFalse(numberFormat.Passed);
            Assert.IsTrue(numberFormat.Methods.Single().Findings.Any(e => e.Category == "environment"));

            var conditionalNull = EffectsInspector.Read([TestAssemblyPath],
                new() { Types = ["RefTrace.EffectFixtures.Hazards"], Method = "FormatNumberWithConditionalNullProvider", Pure = true });
            Assert.IsFalse(conditionalNull.Passed);
            Assert.IsTrue(conditionalNull.Methods.Single().Findings.Any(e => e.Category == "environment"));

            var invariantFormat = EffectsInspector.Read([TestAssemblyPath],
                new() { Types = ["RefTrace.EffectFixtures.Hazards"], Method = "FormatNumberWithInvariantProvider", Pure = true });
            Assert.IsTrue(invariantFormat.Passed);

            var builderFormat = EffectsInspector.Read([TestAssemblyPath],
                new() { Types = ["RefTrace.EffectFixtures.Hazards"], Method = "AppendFormatNumberWithNullProvider", Pure = true });
            Assert.IsFalse(builderFormat.Passed);
            Assert.IsTrue(builderFormat.Methods.Single().Findings.Any(e => e.Category == "environment"));

            var stringFormat = EffectsInspector.Read([TestAssemblyPath],
                new() { Types = ["RefTrace.EffectFixtures.Hazards"], Method = "FormatStringWithNullProvider", Pure = true });
            Assert.IsTrue(stringFormat.Passed);

            // Five null-guarded/coalesced patterns that safely resolve a nullable CultureInfo before formatting must stay pure.
            foreach (var pureMethod in new[]
            {
                "FormatNumberWithNullCoalesceAssign",
                "DoubleToStringWithNullCoalesceAssign",
                "FormatNumberWithTernaryThenNullCoalesce",
                "FormatNumberWithEarlyReturnNullGuard",
                "FormatNumberWithSearchLoopAndFallback"
            })
            {
                var report = EffectsInspector.Read([TestAssemblyPath],
                    new() { Types = ["RefTrace.EffectFixtures.Hazards"], Method = pureMethod, Pure = true });
                Assert.IsTrue(report.Passed, $"Expected {pureMethod} to be pure, but found: {string.Join(", ", report.Methods.Single().Findings.Select(f => f.Category + ":" + f.Evidence.Reason))}");
            }

            // Reassigning after a null check (with the check result on the stack) and catch/finally paths must stay environment.
            foreach (var nullableMethod in new[]
            {
                "FormatNumberWithReassignedAfterNullCheck",
                "FormatNumberInCatchAfterNullInit",
                "FormatNumberInFinallyAfterNullInit"
            })
            {
                var report = EffectsInspector.Read([TestAssemblyPath],
                    new() { Types = ["RefTrace.EffectFixtures.Hazards"], Method = nullableMethod, Pure = true });
                Assert.IsFalse(report.Passed, $"Expected {nullableMethod} to report environment, but it passed as pure.");
                Assert.IsTrue(report.Methods.Single().Findings.Any(e => e.Category == "environment"),
                    $"Expected environment finding for {nullableMethod}.");
            }
        }

        // Takes a safe IntPtr (no function-pointer signature) so only ILOpCode.Calli triggers the unsafe finding.
        private static MemoryStream CreateCalliOnlyPe()
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("Calli.dll"), metadata.GetOrAddGuid(new Guid("1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d")), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("Calli"), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0), default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Fixture"), metadata.GetOrAddString("FnPointers"),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var calliSig = new BlobBuilder();
            new BlobEncoder(calliSig).MethodSignature().Parameters(0, r => r.Void(), _ => { });
            var standAlone = metadata.AddStandaloneSignature(metadata.GetOrAddBlob(calliSig));

            var code = new InstructionEncoder(new BlobBuilder(), new ControlFlowBuilder());
            code.LoadArgument(0);
            code.OpCode(ILOpCode.Calli);
            code.Token(standAlone);
            code.OpCode(ILOpCode.Ret);

            var methodSig = new BlobBuilder();
            new BlobEncoder(methodSig).MethodSignature().Parameters(1, r => r.Void(), p =>
                p.AddParameter().Type().IntPtr());
            var bodies = new BlobBuilder();
            var offset = new MethodBodyStreamEncoder(bodies).AddMethodBody(code);
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("InvokeCalliOnly"), metadata.GetOrAddBlob(methodSig), offset, MetadataTokens.ParameterHandle(1));
            var output = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll), new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
            return new(output.ToArray());
        }

        // Body is just `ret` (no calli) so only the function-pointer parameter signature triggers the unsafe finding.
        private static MemoryStream CreateFunctionPointerSignatureOnlyPe()
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("FnPtrSig.dll"), metadata.GetOrAddGuid(new Guid("2b3c4d5e-6f7a-4b8c-9d0e-1f2a3b4c5d6e")), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("FnPtrSig"), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0), default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Fixture"), metadata.GetOrAddString("FnPointers"),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var code = new InstructionEncoder(new BlobBuilder(), new ControlFlowBuilder());
            code.OpCode(ILOpCode.Ret);

            var methodSig = new BlobBuilder();
            new BlobEncoder(methodSig).MethodSignature().Parameters(1, r => r.Void(), p =>
                p.AddParameter().Type().FunctionPointer().Parameters(0, fr => fr.Void(), _ => { }));
            var bodies = new BlobBuilder();
            var offset = new MethodBodyStreamEncoder(bodies).AddMethodBody(code);
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("SignatureOnly"), metadata.GetOrAddBlob(methodSig), offset, MetadataTokens.ParameterHandle(1));
            var output = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll), new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
            return new(output.ToArray());
        }

        // Body is just `ret` with no parameters, only a function-pointer local variable triggers the unsafe finding.
        private static MemoryStream CreateFunctionPointerLocalOnlyPe()
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("FnPtrLocal.dll"), metadata.GetOrAddGuid(new Guid("3c4d5e6f-7a8b-4c9d-8e0f-1a2b3c4d5e6f")), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("FnPtrLocal"), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0), default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Fixture"), metadata.GetOrAddString("FnPointers"),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var localSig = new BlobBuilder();
            new BlobEncoder(localSig).LocalVariableSignature(1).AddVariable().Type().FunctionPointer().Parameters(0, fr => fr.Void(), _ => { });
            var localSigHandle = metadata.AddStandaloneSignature(metadata.GetOrAddBlob(localSig));

            var code = new InstructionEncoder(new BlobBuilder(), new ControlFlowBuilder());
            code.OpCode(ILOpCode.Ret);

            var methodSig = new BlobBuilder();
            new BlobEncoder(methodSig).MethodSignature().Parameters(0, r => r.Void(), _ => { });
            var bodies = new BlobBuilder();
            var offset = new MethodBodyStreamEncoder(bodies).AddMethodBody(code, localVariablesSignature: localSigHandle);
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("LocalOnly"), metadata.GetOrAddBlob(methodSig), offset, MetadataTokens.ParameterHandle(1));
            var output = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll), new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
            return new(output.ToArray());
        }

        private static MemoryStream CreateLoopPe()
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("Loop.dll"), metadata.GetOrAddGuid(new Guid("0d7a0f5e-7c3b-4a57-9a35-6a3f0c1d2e4b")), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("Loop"), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0), default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            TypeReferenceHandle Reference(string name) => metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString(name));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Fixture"), metadata.GetOrAddString("Loops"),
                Reference("Object"), MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var code = new InstructionEncoder(new BlobBuilder(), new ControlFlowBuilder());
            var (loop, first, second) = (code.DefineLabel(), code.DefineLabel(), code.DefineLabel());
            code.LoadArgument(0);
            code.MarkLabel(loop);
            code.OpCode(ILOpCode.Pop);
            code.LoadArgument(2);
            code.Branch(ILOpCode.Brtrue, first);
            code.LoadArgument(2);
            code.Branch(ILOpCode.Brfalse, second);
            code.OpCode(ILOpCode.Ret);
            code.MarkLabel(first);
            code.LoadArgument(0);
            code.Branch(ILOpCode.Br, loop);
            code.MarkLabel(second);
            code.LoadArgument(1);
            code.Branch(ILOpCode.Br, loop);

            var signature = new BlobBuilder();
            new BlobEncoder(signature).MethodSignature().Parameters(3, result => result.Void(), parameters =>
            {
                parameters.AddParameter().Type().Type(Reference("Version"), isValueType: false);
                parameters.AddParameter().Type().Type(Reference("Uri"), isValueType: false);
                parameters.AddParameter().Type().Boolean();
            });
            var bodies = new BlobBuilder();
            var offset = new MethodBodyStreamEncoder(bodies).AddMethodBody(code);
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL, metadata.GetOrAddString("Carry"),
                metadata.GetOrAddBlob(signature), offset, MetadataTokens.ParameterHandle(1));
            var output = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll), new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
            return new(output.ToArray());
        }

        [TestMethod]
        public void Read_RejectsUnknownEffectCategory()
        {
            var ex = Assert.ThrowsExactly<InspectionException>(() =>
                EffectsInspector.Read([TestAssemblyPath], new() { Forbidden = ["telepathy"] }));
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

        [TestMethod]
        public async Task Cli_Effects_NotesDebugBuildOnStderrForPureAndForbidAndStaysSilentForRelease()
        {
            var dir = Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "debuggable-" + Guid.NewGuid().ToString("N"))).FullName;
            var debugPath = Path.Combine(dir, "DebugSample.dll");
            var releasePath = Path.Combine(dir, "ReleaseSample.dll");
            await File.WriteAllBytesAsync(debugPath, CreateDebuggablePe("DebugSample", isDebug: true), context.CancellationToken);
            await File.WriteAllBytesAsync(releasePath, CreateDebuggablePe("ReleaseSample", isDebug: false), context.CancellationToken);

            var debugPure = await Fixtures.RunCliAsync(context, "effects", debugPath, "--pure");
            Assert.AreEqual(0, debugPure.Exit, debugPure.Output);
            Assert.Contains("DebugSample", debugPure.Error);
            Assert.Contains("Release", debugPure.Error);

            var debugForbid = await Fixtures.RunCliAsync(context, "effects", debugPath, "--forbid", "filesystem");
            Assert.AreEqual(0, debugForbid.Exit, debugForbid.Output);
            Assert.Contains("DebugSample", debugForbid.Error);

            var debugInfoOnly = await Fixtures.RunCliAsync(context, "effects", debugPath);
            Assert.AreEqual(0, debugInfoOnly.Exit, debugInfoOnly.Output);
            Assert.AreEqual("", debugInfoOnly.Error);

            var releasePure = await Fixtures.RunCliAsync(context, "effects", releasePath, "--pure");
            Assert.AreEqual(0, releasePure.Exit, releasePure.Output);
            Assert.AreEqual("", releasePure.Error);
        }

        [TestMethod]
        public void Read_ResolvesMultipleGenericInterfaceImplementationsIndependently()
        {
            var intCall = EffectsInspector.Read([TestAssemblyPath],
                new() { Types = ["RefTrace.EffectFixtures.DualHandlerCaller"], Method = "CallInt", Pure = true });
            Assert.IsTrue(intCall.Passed,
                $"Expected CallInt via IDualHandler<int> to be pure, but found: {string.Join(", ", intCall.Methods.Single().Findings.Select(f => f.Category + ":" + f.Evidence.Reason))}");

            var stringCall = EffectsInspector.Read([TestAssemblyPath],
                new() { Types = ["RefTrace.EffectFixtures.DualHandlerCaller"], Method = "CallString", Pure = true });
            Assert.IsFalse(stringCall.Passed,
                "Calling IDualHandler<string>.Handle on DualHandler must resolve the impure string implementation, not the first matching interface.");
            Assert.IsTrue(stringCall.Methods.Single().Findings.Any(f => f.Category == "filesystem"));
        }

        [TestMethod]
        public void Read_RoundTripDateTimeFormatsWithNullProviderArePure()
        {
            foreach (var pureMethod in new[] { "DateTimeRoundTripWithNullProvider", "DateTimeOffsetSortableWithNullProvider" })
            {
                var report = EffectsInspector.Read([TestAssemblyPath],
                    new() { Types = ["RefTrace.EffectFixtures.Hazards"], Method = pureMethod, Pure = true });
                Assert.IsTrue(report.Passed,
                    $"Expected {pureMethod} to be pure, but found: {string.Join(", ", report.Methods.Single().Findings.Select(f => f.Category + ":" + f.Evidence.Reason))}");
            }

            var general = EffectsInspector.Read([TestAssemblyPath],
                new() { Types = ["RefTrace.EffectFixtures.Hazards"], Method = "DateTimeGeneralWithNullProvider", Pure = true });
            Assert.IsFalse(general.Passed);
            Assert.IsTrue(general.Methods.Single().Findings.Any(f => f.Category == "environment"));
        }

        [TestMethod]
        public void Read_ReversedCgtUnAgainstNullDoesNotClearNullability()
        {
            using var reversedPe = CreateCgtUnNullCheckPe(reversed: true);
            var reversedReport = EffectsInspector.Read([(reversedPe, "reversed-cgtun.dll")],
                new() { Method = "Format", Pure = true });
            Assert.IsFalse(reversedReport.Passed,
                "cgt.un(ldnull, arg0) is always false and must never mark arg0 as non-null.");
            Assert.IsTrue(reversedReport.Methods.Single().Findings.Any(f => f.Category == "environment"));

            using var normalPe = CreateCgtUnNullCheckPe(reversed: false);
            var normalReport = EffectsInspector.Read([(normalPe, "normal-cgtun.dll")],
                new() { Method = "Format", Pure = true });
            Assert.IsTrue(normalReport.Passed,
                "cgt.un(arg0, ldnull) proves arg0 is non-null on the true branch.");
        }

        private static MemoryStream CreateCgtUnNullCheckPe(bool reversed)
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("CgtUnFixture.dll"),
                metadata.GetOrAddGuid(reversed ? new Guid("6c7d8e9f-0123-4234-9567-89abcdef0123") : new Guid("7d8e9f01-1234-4345-a678-9abcdef01234")),
                default, default);
            metadata.AddAssembly(metadata.GetOrAddString("CgtUnFixture"), new Version(1, 0, 0, 0),
                default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0),
                default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            var doubleRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Double"));
            var formatProviderRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("IFormatProvider"));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Fixture"), metadata.GetOrAddString("NullCheckOrder"),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var toStringSig = new BlobBuilder();
            new BlobEncoder(toStringSig).MethodSignature(isInstanceMethod: true).Parameters(1, r => r.Type().String(), p =>
                p.AddParameter().Type().Type(formatProviderRef, isValueType: false));
            var doubleToString = metadata.AddMemberReference(doubleRef, metadata.GetOrAddString("ToString"), metadata.GetOrAddBlob(toStringSig));

            var code = new InstructionEncoder(new BlobBuilder(), new ControlFlowBuilder());
            var keep = code.DefineLabel();
            var skip = code.DefineLabel();
            code.LoadArgument(2);
            code.Branch(ILOpCode.Brfalse_s, keep);
            code.OpCode(ILOpCode.Ldnull);
            code.OpCode(ILOpCode.Starg_s);
            code.CodeBuilder.WriteByte(0);
            code.MarkLabel(keep);
            if (reversed)
            {
                code.OpCode(ILOpCode.Ldnull);
                code.LoadArgument(0);
            }
            else
            {
                code.LoadArgument(0);
                code.OpCode(ILOpCode.Ldnull);
            }
            code.OpCode(ILOpCode.Cgt_un);
            code.Branch(ILOpCode.Brfalse_s, skip);
            code.OpCode(ILOpCode.Ldarga_s);
            code.CodeBuilder.WriteByte(1);
            code.LoadArgument(0);
            code.Call(doubleToString);
            code.OpCode(ILOpCode.Ret);
            code.MarkLabel(skip);
            code.LoadString(metadata.GetOrAddUserString(""));
            code.OpCode(ILOpCode.Ret);

            var methodSig = new BlobBuilder();
            new BlobEncoder(methodSig).MethodSignature().Parameters(3, r => r.Type().String(), p =>
            {
                p.AddParameter().Type().Type(formatProviderRef, isValueType: false);
                p.AddParameter().Type().Double();
                p.AddParameter().Type().Boolean();
            });
            var bodies = new BlobBuilder();
            var offset = new MethodBodyStreamEncoder(bodies).AddMethodBody(code);
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("Format"), metadata.GetOrAddBlob(methodSig), offset, MetadataTokens.ParameterHandle(1));
            var output = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll), new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
            return new(output.ToArray());
        }

        private static byte[] CreateDebuggablePe(string assemblyName, bool isDebug)
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString(assemblyName + ".dll"),
                metadata.GetOrAddGuid(isDebug ? new Guid("4a5b6c7d-8e9f-4012-a345-6789abcdef01") : new Guid("5b6c7d8e-9f01-4123-b456-789abcdef012")),
                default, default);
            var asm = metadata.AddAssembly(metadata.GetOrAddString(assemblyName), new Version(1, 0, 0, 0),
                default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0),
                default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Fixture"), metadata.GetOrAddString("Sample"),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var dbgAttr = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System.Diagnostics"), metadata.GetOrAddString("DebuggableAttribute"));
            var modesType = metadata.AddTypeReference(dbgAttr, default, metadata.GetOrAddString("DebuggingModes"));
            var ctorSig = new BlobBuilder();
            new BlobEncoder(ctorSig).MethodSignature(isInstanceMethod: true).Parameters(1, r => r.Void(), p =>
                p.AddParameter().Type().Type(modesType, isValueType: true));
            var dbgCtor = metadata.AddMemberReference(dbgAttr, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(ctorSig));
            var attrBlob = new BlobBuilder();
            attrBlob.WriteUInt16(1);
            var modes = isDebug
                ? System.Diagnostics.DebuggableAttribute.DebuggingModes.Default | System.Diagnostics.DebuggableAttribute.DebuggingModes.DisableOptimizations
                : System.Diagnostics.DebuggableAttribute.DebuggingModes.IgnoreSymbolStoreSequencePoints;
            attrBlob.WriteInt32((int)modes);
            attrBlob.WriteUInt16(0);
            metadata.AddCustomAttribute(asm, dbgCtor, metadata.GetOrAddBlob(attrBlob));

            var code = new InstructionEncoder(new BlobBuilder(), new ControlFlowBuilder());
            code.OpCode(ILOpCode.Ret);
            var methodSig = new BlobBuilder();
            new BlobEncoder(methodSig).MethodSignature().Parameters(0, r => r.Void(), _ => { });
            var bodies = new BlobBuilder();
            var offset = new MethodBodyStreamEncoder(bodies).AddMethodBody(code);
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("NoOp"), metadata.GetOrAddBlob(methodSig), offset, MetadataTokens.ParameterHandle(1));
            var output = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll), new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
            return output.ToArray();
        }

        [TestMethod]
        public void Read_IncludesTopLevelProgramAndDetectsStaticFieldMutations()
        {
            var cliReport = EffectsInspector.Read(
                [typeof(Cli.CliApplication).Assembly.Location],
                new() { Types = ["Program"] });

            var entry = Assert.ContainsSingle(m => m.Method == "<Main>$", cliReport.Methods);
            Assert.IsFalse(entry.PureInScannedAssemblies);
            Assert.Contains("environment", entry.DirectCategories);

            using var stream = CreateTopLevelProgramPe();
            var peReport = EffectsInspector.Read([(stream, "TopLevelProgramFixture.dll")], new() { Types = ["Program"], Forbidden = ["mutable-static"] });

            Assert.IsFalse(peReport.Passed);
            Assert.Contains("mutable-static", Assert.ContainsSingle(m => m.Method == "Write", peReport.Methods).DirectCategories);
            Assert.Contains("mutable-static", Assert.ContainsSingle(m => m.Method == "Read", peReport.Methods).DirectCategories);
        }

        private static MemoryStream CreateTopLevelProgramPe()
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("TopLevelProgramFixture.dll"),
                metadata.GetOrAddGuid(new Guid("2c3d4e5f-6789-4012-b345-6789abcdef01")), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("TopLevelProgramFixture"), new Version(1, 0, 0, 0),
                default, default, 0, AssemblyHashAlgorithm.None);
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0),
                default, default, 0, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var objRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
            var programType = metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("Program"),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var cgAttr = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System.Runtime.CompilerServices"), metadata.GetOrAddString("CompilerGeneratedAttribute"));
            var ctorSig = new BlobBuilder();
            new BlobEncoder(ctorSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Void(), _ => { });
            var cgCtor = metadata.AddMemberReference(cgAttr, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(ctorSig));
            var attrBlob = new BlobBuilder();
            attrBlob.WriteUInt16(1);
            attrBlob.WriteUInt16(0);
            metadata.AddCustomAttribute(programType, cgCtor, metadata.GetOrAddBlob(attrBlob));

            var fieldSig = new BlobBuilder();
            new BlobEncoder(fieldSig).FieldSignature().Int32();
            var countField = metadata.AddFieldDefinition(FieldAttributes.Private | FieldAttributes.Static,
                metadata.GetOrAddString("s_count"), metadata.GetOrAddBlob(fieldSig));

            var bodies = new BlobBuilder();
            var encoder = new MethodBodyStreamEncoder(bodies);

            var mainIl = new InstructionEncoder(new BlobBuilder());
            mainIl.OpCode(ILOpCode.Ret);
            var voidSig = new BlobBuilder();
            new BlobEncoder(voidSig).MethodSignature().Parameters(0, r => r.Void(), _ => { });
            var voidSigBlob = metadata.GetOrAddBlob(voidSig);
            metadata.AddMethodDefinition(MethodAttributes.Private | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("<Main>$"), voidSigBlob, encoder.AddMethodBody(mainIl), MetadataTokens.ParameterHandle(1));

            var writeIl = new InstructionEncoder(new BlobBuilder());
            writeIl.LoadConstantI4(1);
            writeIl.OpCode(ILOpCode.Stsfld);
            writeIl.Token(countField);
            writeIl.OpCode(ILOpCode.Ret);
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("Write"), voidSigBlob, encoder.AddMethodBody(writeIl), MetadataTokens.ParameterHandle(1));

            var readIl = new InstructionEncoder(new BlobBuilder());
            readIl.OpCode(ILOpCode.Ldsfld);
            readIl.Token(countField);
            readIl.OpCode(ILOpCode.Ret);
            var intSig = new BlobBuilder();
            new BlobEncoder(intSig).MethodSignature().Parameters(0, r => r.Type().Int32(), _ => { });
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("Read"), metadata.GetOrAddBlob(intSig), encoder.AddMethodBody(readIl), MetadataTokens.ParameterHandle(1));

            var output = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll), new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
            return new(output.ToArray());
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

        public static string FormatNumberWithNullProvider(double value)
            => string.Format((IFormatProvider?)null, "{0}", value);

        public static string FormatNumberWithConditionalNullProvider(bool useNull, double value)
            => string.Format(useNull ? null : System.Globalization.CultureInfo.InvariantCulture, "{0}", value);

        public static string FormatNumberWithInvariantProvider(double value)
            => string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}", value);

        public static string AppendFormatNumberWithNullProvider(double value)
            => new System.Text.StringBuilder().AppendFormat((IFormatProvider?)null, "{0}", value).ToString();

        public static string FormatStringWithNullProvider(string value)
            => string.Format((IFormatProvider?)null, "{0}", value);

        public static string FormatNumberWithNullCoalesceAssign(bool useGerman, double value)
        {
            System.Globalization.CultureInfo? provider = null;
            if (useGerman) provider = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            provider ??= System.Globalization.CultureInfo.InvariantCulture;
            return string.Format(provider, "{0}", value);
        }

        public static string DoubleToStringWithNullCoalesceAssign(bool useGerman, double value)
        {
            System.Globalization.CultureInfo? provider = null;
            if (useGerman) provider = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            provider ??= System.Globalization.CultureInfo.InvariantCulture;
            return value.ToString(provider);
        }

        public static string FormatNumberWithTernaryThenNullCoalesce(bool useGerman, double value)
            => string.Format((useGerman ? System.Globalization.CultureInfo.GetCultureInfo("de-DE") : null) ?? System.Globalization.CultureInfo.InvariantCulture, "{0}", value);

        public static string FormatNumberWithEarlyReturnNullGuard(bool useGerman, double value)
        {
            System.Globalization.CultureInfo? provider = useGerman ? System.Globalization.CultureInfo.GetCultureInfo("de-DE") : null;
            if (provider is null) return "";
            return string.Format(provider, "{0}", value);
        }

        public static string FormatNumberWithSearchLoopAndFallback(string[] names, double value)
        {
            System.Globalization.CultureInfo? found = null;
            foreach (var name in names)
            {
                if (string.Equals(name, "de-DE", StringComparison.Ordinal))
                {
                    found = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
                    break;
                }
            }
            if (found is null) found = System.Globalization.CultureInfo.InvariantCulture;
            return string.Format(found, "{0}", value);
        }

        public static string FormatNumberWithReassignedAfterNullCheck(bool first, bool second, double value)
        {
            System.Globalization.CultureInfo? provider = first ? System.Globalization.CultureInfo.InvariantCulture : null;
            var has = provider != null;
            provider = second ? null : System.Globalization.CultureInfo.InvariantCulture;
            if (has) return string.Format(provider, "{0}", value);
            return "";
        }

        public static string FormatNumberInCatchAfterNullInit(System.Globalization.CultureInfo[] all, double value)
        {
            System.Globalization.CultureInfo? provider = null;
            try
            {
                provider = all[3];
            }
            catch (IndexOutOfRangeException)
            {
                return string.Format(provider, "{0}", value);
            }
            return "";
        }

        public static string FormatNumberInFinallyAfterNullInit(System.Globalization.CultureInfo[] all, double value)
        {
            System.Globalization.CultureInfo? provider = null;
            string formatted;
            try
            {
                provider = all[3];
            }
            finally
            {
                formatted = string.Format(provider, "{0}", value);
            }
            return formatted;
        }

        public static string DateTimeRoundTripWithNullProvider(DateTime dt) => dt.ToString("O", null);
        public static string DateTimeOffsetSortableWithNullProvider(DateTimeOffset dto) => dto.ToString("s", null);
        public static string DateTimeGeneralWithNullProvider(DateTime dt) => dt.ToString("G", null);
    }

    public interface IDualHandler<in T>
    {
        string Handle(T value);
    }

    public sealed class DualHandler : IDualHandler<int>, IDualHandler<string>
    {
        public string Handle(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        public string Handle(string value) => File.Exists(value) ? "yes" : "no";
    }

    public static class DualHandlerCaller
    {
        public static string CallInt(DualHandler handler) => ((IDualHandler<int>)handler).Handle(1);
        public static string CallString(DualHandler handler) => ((IDualHandler<string>)handler).Handle("x");
    }
}
