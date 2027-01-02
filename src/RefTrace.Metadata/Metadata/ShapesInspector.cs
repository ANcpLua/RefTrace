using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RefTrace.Core;

namespace RefTrace.Metadata;

public static class ShapesInspector
{
    private const string FactoryImplementationMarker = "<factory>";
    private const string InstanceImplementationMarker = "<instance>";
    // The key of a keyed service that is no string literal. A literal stands in quotes, and null is a service without a key.
    private const string SomeKey = "?";

    public static IReadOnlyList<string> PolicyKinds { get; } =
    [
        "captive-dependency",
        "ctor-cycle",
        "unreachable"
    ];

    private static readonly HashSet<string> ValidPolicyKinds = new(PolicyKinds, StringComparer.Ordinal);

    private static readonly HashSet<string> EntryAttributes = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.ModuleInitializerAttribute",
        "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestInitializeAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestCleanupAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.ClassInitializeAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.ClassCleanupAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.AssemblyInitializeAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.AssemblyCleanupAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.DynamicDataAttribute",
        "Xunit.FactAttribute",
        "Xunit.TheoryAttribute",
        "NUnit.Framework.TestAttribute",
        "NUnit.Framework.TestCaseAttribute",
        "NUnit.Framework.SetUpAttribute",
        "NUnit.Framework.TearDownAttribute"
    };

    // ASP.NET Core and the host create the type argument of these and call its public methods, so no call to them is in any IL.
    private static readonly HashSet<string> CreatesItsTypeArgument = new(StringComparer.Ordinal)
    {
        "AddCheck", "AddEndpointFilter", "AddExceptionHandler", "AddHostedService", "AddOptions", "AddTypeActivatedCheck",
        "Configure", "ConfigureOptions", "MapGrpcService", "MapHub", "UseMiddleware", "UseStartup"
    };

    private static readonly string[] BuiltInGatePatterns =
    [
        "*.IFeatureManager.IsEnabledAsync",
        "*.IFeatureManagerSnapshot.IsEnabledAsync",
        "*.IVariantFeatureManager.*",
        "Microsoft.Extensions.Configuration.IConfiguration.get_Item",
        "Microsoft.Extensions.Configuration.IConfiguration.GetSection",
        "Microsoft.Extensions.Configuration.ConfigurationBinder.GetValue",
        "Microsoft.Extensions.Configuration.ConfigurationExtensions.GetConnectionString",
        "System.AppContext.TryGetSwitch",
        "System.Environment.GetEnvironmentVariable"
    ];

    public static ShapesReport Read(
        IReadOnlyList<string> paths,
        IReadOnlyList<string>? entryPatterns = null,
        IReadOnlyList<string>? gateCallPatterns = null,
        IReadOnlyList<string>? failOnKinds = null,
        string? typeFilter = null)
    {
        if (paths.Count == 0)
            throw new InspectionException("invalid-argument", "Specify at least one managed DLL or EXE.");
        var policies = ValidatePolicyKinds(failOnKinds);
        var opened = new List<(FileStream Stream, string Path)>(paths.Count);
        try
        {
            foreach (var path in paths)
            {
                var fullPath = Path.GetFullPath(path);
                opened.Add((PeMetadata.Open(fullPath), fullPath));
                PeMetadata.RequireCode(opened[^1].Stream, fullPath);
            }
            return ReadCore(opened.Select(item => ((Stream)item.Stream, item.Path)).ToArray(),
                entryPatterns ?? [], gateCallPatterns ?? [], policies, typeFilter, mustMatch: true);
        }
        finally
        {
            foreach (var item in opened) item.Stream.Dispose();
        }
    }

    // `ref diff` reads each side on its own, and a type that is new or gone is missing on one of them.
    public static ShapesReport Read(
        IReadOnlyList<(Stream Stream, string SourcePath)> inputs,
        IReadOnlyList<string>? entryPatterns = null,
        IReadOnlyList<string>? gateCallPatterns = null,
        IReadOnlyList<string>? failOnKinds = null,
        string? typeFilter = null)
    {
        if (inputs.Count == 0)
            throw new InspectionException("invalid-argument", "Specify at least one managed DLL or EXE.");
        return ReadCore(inputs, entryPatterns ?? [], gateCallPatterns ?? [], ValidatePolicyKinds(failOnKinds), typeFilter, mustMatch: false);
    }

    private static string[] ValidatePolicyKinds(IReadOnlyList<string>? failOnKinds)
    {
        if (failOnKinds is null || failOnKinds.Count == 0) return [];
        var list = new List<string>(failOnKinds.Count);
        foreach (var raw in failOnKinds)
        {
            var kind = raw.Trim();
            if (!ValidPolicyKinds.Contains(kind))
                throw new InspectionException("invalid-argument",
                    $"Unknown --fail-on kind '{raw}'. Valid kinds: {string.Join(", ", PolicyKinds)}.");
            if (!list.Contains(kind, StringComparer.Ordinal))
                list.Add(kind);
        }
        return [.. list.OrderBy(k => k, StringComparer.Ordinal)];
    }

    private sealed record TypeShapeInfo(
        string Assembly,
        bool IsPubliclyVisible,
        bool IsAbstractOrInterface,
        IReadOnlyList<(string Assembly, string Type)> BaseAndInterfaces,
        IReadOnlyList<(string Name, string FieldAssembly, string FieldType, string? ElementAssembly, string? ElementType)> InstanceFields,
        IReadOnlyList<IReadOnlyList<(string ParamAssembly, string ParamType, string? ElementAssembly, string? ElementType, string? Key)>> Constructors);

    private sealed record DiRegistrationEntry(
        DiRegistration Report,
        string ServiceAssembly,
        string ImplementationAssembly,
        bool IsConstructedByDi,
        string? Key);

    private static ShapesReport ReadCore(
        IReadOnlyList<(Stream Stream, string SourcePath)> inputs,
        IReadOnlyList<string> entryPatterns,
        IReadOnlyList<string> gateCallPatterns,
        string[] failOnKinds,
        string? typeFilter,
        bool mustMatch)
    {
        var graphBuilder = new CallGraphBuilder();
        var typeInfosByKey = new Dictionary<(string Assembly, string Type), TypeShapeInfo>();
        var explicitOverrides = new List<(MethodId Declared, MethodId Body)>();
        var attributeConstructors = new HashSet<MethodId>();
        var generatedTypes = new HashSet<(string Assembly, string Type)>();
        var generatedAccessors = new HashSet<MethodId>();
        var registrationEntries = new List<DiRegistrationEntry>();
        var createdByFramework = new HashSet<(string Assembly, string Type)>();
        var implicitConstructors = new HashSet<MethodId>();
        var bodies = new Dictionary<MethodId, (string AssemblyPath, MethodDefinitionHandle Body)>();
        using var locations = new SourceLocations();
        var gates = new List<GateCallSite>();
        var delegatedCallsByType = new Dictionary<(string Assembly, string Type), Dictionary<(string Assembly, string Type), HashSet<string>>>();
        var typesScanned = 0;

        string[] allGatePatterns = [.. BuiltInGatePatterns, .. gateCallPatterns];

        foreach (var (stream, sourcePath) in inputs)
        {
            using var pe = LayersInspector.OpenPeReader(stream);
            if (!pe.HasMetadata)
                throw new InspectionException("unsupported-artifact", $"IL analysis requires a managed PE with metadata: {sourcePath}");
            var reader = pe.GetMetadataReader();
            if (!reader.IsAssembly)
                throw new InspectionException("unsupported-artifact", $"Expected an assembly manifest: {sourcePath}");

            var names = new MetadataNames(reader);
            var callGraphSig = new CallGraphBuilder.SignatureProvider(names);
            var stateMachines = MetadataOwners.StateMachineOwners(reader, names);
            var sigTypes = new TypeArgSignatureProvider(names);

            var handleToMethodId = graphBuilder.RegisterAssembly(sourcePath, pe, reader, names, callGraphSig, stateMachines);

            foreach (var caHandle in reader.CustomAttributes)
            {
                var ca = reader.GetCustomAttribute(caHandle);
                if (CallGraphBuilder.TryResolveMethodId(reader, names, callGraphSig, ca.Constructor, out var ctorId))
                    attributeConstructors.Add(ctorId);
                createdByFramework.UnionWith(TypesNamedBy(ca, sigTypes));
            }

            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var typeDef = reader.GetTypeDefinition(typeHandle);
                var rawName = names.Type(typeHandle);
                var logical = MetadataOwners.LogicalDeclaredType(reader, names, typeHandle, stateMachines);
                var isDeclared = logical == rawName;

                if (HasGeneratedCodeInTypeChain(reader, names, typeHandle))
                    generatedTypes.Add((names.AssemblyName, rawName));

                CollectGeneratedAccessors(reader, names, callGraphSig, typeDef, generatedAccessors);

                if (isDeclared)
                {
                    typesScanned++;
                    var isPublic = IsExternallyAccessible(reader, typeHandle);
                    var isAbstractOrInterface = typeDef.Attributes.HasFlag(TypeAttributes.Interface)
                        || typeDef.Attributes.HasFlag(TypeAttributes.Abstract);

                    var parents = new List<(string Assembly, string Type)>();
                    if (!typeDef.BaseType.IsNil)
                    {
                        var baseName = names.Type(typeDef.BaseType);
                        if (baseName is not ("System.Object" or "System.ValueType" or "System.Enum" or "System.MulticastDelegate" or "System.Delegate"))
                            parents.Add((names.Scope(typeDef.BaseType), baseName));
                    }
                    foreach (var ifaceHandle in typeDef.GetInterfaceImplementations())
                    {
                        var iface = reader.GetInterfaceImplementation(ifaceHandle).Interface;
                        parents.Add((names.Scope(iface), names.Type(iface)));
                    }

                    var fields = new List<(string Name, string FieldAssembly, string FieldType, string? ElementAssembly, string? ElementType)>();
                    foreach (var fieldHandle in typeDef.GetFields())
                    {
                        var field = reader.GetFieldDefinition(fieldHandle);
                        if (field.Attributes.HasFlag(FieldAttributes.Static)) continue;
                        var decoded = field.DecodeSignature(sigTypes, null);
                        fields.Add((reader.GetString(field.Name), decoded.Assembly, decoded.Name, decoded.ElementAssembly, decoded.ElementName));
                    }

                    var publicCtors = new List<IReadOnlyList<(string ParamAssembly, string ParamType, string? ElementAssembly, string? ElementType, string? Key)>>();
                    var internalCtors = new List<IReadOnlyList<(string ParamAssembly, string ParamType, string? ElementAssembly, string? ElementType, string? Key)>>();
                    foreach (var methodHandle in typeDef.GetMethods())
                    {
                        var method = reader.GetMethodDefinition(methodHandle);
                        if (reader.GetString(method.Name) != ".ctor" || method.Attributes.HasFlag(MethodAttributes.Static))
                            continue;
                        var access = method.Attributes & MethodAttributes.MemberAccessMask;
                        if (access is not (MethodAttributes.Public or MethodAttributes.Assembly or MethodAttributes.FamORAssem))
                            continue;
                        var sig = method.DecodeSignature(sigTypes, null);
                        var keys = ServiceKeys(reader, names, sigTypes, method);
                        var paramList = sig.ParameterTypes.Select((p, i) => (p.Assembly, p.Name, p.ElementAssembly, p.ElementName, keys.GetValueOrDefault(i + 1))).ToArray();
                        if (access == MethodAttributes.Public)
                            publicCtors.Add(paramList);
                        else
                            internalCtors.Add(paramList);
                    }

                    var shapeInfo = new TypeShapeInfo(names.AssemblyName, isPublic, isAbstractOrInterface,
                        parents, fields, publicCtors.Count > 0 ? publicCtors : internalCtors);
                    typeInfosByKey[(names.AssemblyName, rawName)] = shapeInfo;

                    foreach (var implHandle in typeDef.GetMethodImplementations())
                    {
                        var impl = reader.GetMethodImplementation(implHandle);
                        if (CallGraphBuilder.TryResolveMethodId(reader, names, callGraphSig, impl.MethodDeclaration, out var declaredId)
                            && CallGraphBuilder.TryResolveMethodId(reader, names, callGraphSig, impl.MethodBody, out var bodyId))
                        {
                            explicitOverrides.Add((declaredId, bodyId));
                        }
                    }
                }

                // Scan IL bodies once for call graph, DI registrations, gate calls, and decorator delegations.
                foreach (var methodHandle in typeDef.GetMethods())
                {
                    var method = reader.GetMethodDefinition(methodHandle);
                    if (method.RelativeVirtualAddress == 0
                        || (method.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL)
                        continue;

                    var rawMethodName = reader.GetString(method.Name);
                    var ownerType = logical ?? rawName;
                    var callerLocation = rawMethodName == "MoveNext" && stateMachines.TryGetValue(rawName, out var sm)
                        ? sm.QualifiedMethod
                        : rawName + "." + rawMethodName;
                    var callerToken = "0x" + MetadataTokens.GetToken(methodHandle).ToString("x8", CultureInfo.InvariantCulture);

                    var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                    var operations = IlReader.Decode(body.GetILContent().AsSpan());

                    graphBuilder.RecordMethodBody(reader, names, callGraphSig, stateMachines, handleToMethodId,
                        rawName, methodHandle, rawMethodName, operations);

                    var id = handleToMethodId[methodHandle];
                    if (rawMethodName == ".ctor" && id.ParameterSignature.Length == 0 && IsImplicitConstructor(reader, names, typeDef, method, operations))
                        implicitConstructors.Add(id);
                    // The lines of an async method or an iterator stand at the MoveNext of its state machine.
                    if (rawMethodName == "MoveNext" && stateMachines.TryGetValue(rawName, out var machine))
                        bodies[handleToMethodId[machine.Handle]] = (sourcePath, methodHandle);
                    else
                        bodies.TryAdd(id, (sourcePath, methodHandle));

                    var isDeclaredInstanceMethod = isDeclared && !method.Attributes.HasFlag(MethodAttributes.Static);
                    ScanMethodBody(reader, names, sigTypes, body, operations, names.AssemblyName, ownerType,
                        rawMethodName, isDeclaredInstanceMethod, callerLocation, callerToken,
                        allGatePatterns, delegatedCallsByType, registrationEntries, createdByFramework, gates);
                }
            }
        }

        var graph = graphBuilder.Build();
        if (mustMatch && typeFilter is not null && !typeInfosByKey.Keys.Any(key => MatchesTypeFilter(key.Type, typeFilter)))
            throw InspectionException.NoTypeMatches("type", typeFilter);

        // 1. Reachability & Unreachable private/internal methods.
        var unreachable = ComputeUnreachable(graph, typeInfosByKey, explicitOverrides,
            attributeConstructors, generatedTypes, generatedAccessors, implicitConstructors, registrationEntries, createdByFramework, entryPatterns, typeFilter,
            id => bodies.TryGetValue(id, out var at) ? locations.Find(at.AssemblyPath, at.Body, 0) : null);

        // 2. DI Captive Dependencies & Constructor Cycles.
        var (captive, ctorCycles) = AnalyzeDiWiring(typeInfosByKey, registrationEntries, typeFilter);

        // 3. Decorators / Composites.
        var decorators = DetectDecorators(typeInfosByKey, delegatedCallsByType, typeFilter);

        // 4. Filter and deterministically order gates & registrations.
        var filteredGates = gates
            .Where(g => MatchesTypeFilter(ExtractTypeFromCaller(g.Caller), typeFilter))
            .Distinct()
            .OrderBy(g => g.Caller, StringComparer.Ordinal)
            .ThenBy(g => g.IlOffset)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToArray();

        var orderedRegistrations = registrationEntries
            .Select(e => e.Report)
            .Distinct()
            .OrderBy(r => r.ServiceType, StringComparer.Ordinal)
            .ThenBy(r => r.ImplementationType, StringComparer.Ordinal)
            .ThenBy(r => r.Lifetime, StringComparer.Ordinal)
            .ThenBy(r => r.Caller, StringComparer.Ordinal)
            .ThenBy(r => r.IlOffset)
            .ToArray();

        var failSet = new HashSet<string>(failOnKinds, StringComparer.Ordinal);
        var passed = (!failSet.Contains("captive-dependency") || captive.Count == 0)
            && (!failSet.Contains("ctor-cycle") || ctorCycles.Count == 0)
            && (!failSet.Contains("unreachable") || unreachable.Count == 0);

        return new(graph.SourcePaths, graph.Assemblies, typesScanned, graph.MethodBodiesScanned,
            passed, failOnKinds, unreachable, orderedRegistrations, captive, ctorCycles, decorators, filteredGates,
            ["Reachability traces static IL calls, delegate targets, static constructors, custom attribute constructors, and virtual/interface overrides from entry points and externally accessible APIs; reflection or dynamic invocation is not proven absent.",
             "DI lifetime analysis inspects static constructor parameters and Add*/TryAdd* registrations present in the scanned assemblies; factory delegates and external registration assemblies are not resolved.",
             "Gate detection reports string literals (ldstr) passed into matching gate calls; dynamically computed keys are not evaluated."]);
    }

    private enum StackValueKind : byte
    {
        Unknown,
        This,
        StringLiteral,
        TypeToken,
        TypeOf
    }

    private readonly record struct StackValue(StackValueKind Kind, string? StringValue, DecodedType TypeValue)
    {
        public static readonly StackValue Unknown = default;
        public static readonly StackValue This = new(StackValueKind.This, null, default);
        public static StackValue StringLiteral(string value) => new(StackValueKind.StringLiteral, value, default);
        public static StackValue TypeToken(DecodedType type) => new(StackValueKind.TypeToken, null, type);
        public static StackValue TypeOf(DecodedType type) => new(StackValueKind.TypeOf, null, type);
    }

    private static void ScanMethodBody(
        MetadataReader reader,
        MetadataNames names,
        TypeArgSignatureProvider sigTypes,
        MethodBodyBlock body,
        IReadOnlyList<IlOperation> operations,
        string ownerAssembly,
        string ownerType,
        string rawMethodName,
        bool isDeclaredInstanceMethod,
        string callerLocation,
        string callerToken,
        string[] allGatePatterns,
        Dictionary<(string Assembly, string Type), Dictionary<(string Assembly, string Type), HashSet<string>>> delegatedCallsByType,
        List<DiRegistrationEntry> registrations,
        HashSet<(string Assembly, string Type)> createdByFramework,
        List<GateCallSite> gates)
    {
        var savedStacks = new Dictionary<int, StackValue[]>();
        var savedLocals = new Dictionary<int, Dictionary<int, StackValue>>();
        var backwardBranchTargets = new HashSet<int>();
        var addressTakenLocals = new HashSet<int>();

        foreach (var region in body.ExceptionRegions)
        {
            if (region.Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter)
            {
                savedStacks[region.HandlerOffset] = [StackValue.Unknown];
                savedLocals[region.HandlerOffset] = [];
                if (region.Kind == ExceptionRegionKind.Filter)
                {
                    savedStacks[region.FilterOffset] = [StackValue.Unknown];
                    savedLocals[region.FilterOffset] = [];
                }
            }
            else
            {
                savedStacks[region.HandlerOffset] = [];
                savedLocals[region.HandlerOffset] = [];
            }
        }

        for (var i = 0; i < operations.Count; i++)
        {
            var op = operations[i];
            if (op.Code is ILOpCode.Ldloca or ILOpCode.Ldloca_s)
            {
                addressTakenLocals.Add(op.Operand);
            }
            else if (op.Code == ILOpCode.Switch && op.Targets is { } targets)
            {
                foreach (var target in targets)
                    if (target <= op.Offset) backwardBranchTargets.Add(target);
            }
            else if (IsBranchOpCode(op.Code) && op.Operand <= op.Offset)
            {
                backwardBranchTargets.Add(op.Operand);
            }
        }

        var stack = new List<StackValue>(8);
        var locals = new Dictionary<int, StackValue>();
        var flowUnreachable = false;

        void MergeBranchTarget(int targetOffset, IReadOnlyList<StackValue> currentStack, Dictionary<int, StackValue> currentLocals)
        {
            if (savedStacks.TryGetValue(targetOffset, out var existingStack))
            {
                var merged = new StackValue[Math.Min(existingStack.Length, currentStack.Count)];
                for (var idx = 0; idx < merged.Length; idx++)
                    merged[idx] = existingStack[idx] == currentStack[idx] ? existingStack[idx] : StackValue.Unknown;
                savedStacks[targetOffset] = merged;
            }
            else
            {
                savedStacks[targetOffset] = [.. currentStack];
            }

            if (savedLocals.TryGetValue(targetOffset, out var existingLocals))
            {
                IntersectLocals(existingLocals, currentLocals);
            }
            else
            {
                savedLocals[targetOffset] = new(currentLocals);
            }
        }

        StackValue Pop()
        {
            if (stack.Count == 0) return StackValue.Unknown;
            var value = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            return value;
        }

        void PopMany(int count)
        {
            if (count <= 0) return;
            if (count >= stack.Count) stack.Clear();
            else stack.RemoveRange(stack.Count - count, count);
        }

        for (var i = 0; i < operations.Count; i++)
        {
            var op = operations[i];

            if (savedStacks.TryGetValue(op.Offset, out var incomingStack))
            {
                if (flowUnreachable)
                {
                    stack.Clear();
                    stack.AddRange(incomingStack);
                    locals.Clear();
                    if (savedLocals.TryGetValue(op.Offset, out var incomingLocals))
                    {
                        foreach (var kv in incomingLocals) locals[kv.Key] = kv.Value;
                    }
                }
                else
                {
                    var minLen = Math.Min(stack.Count, incomingStack.Length);
                    if (stack.Count > minLen)
                        stack.RemoveRange(minLen, stack.Count - minLen);
                    for (var idx = 0; idx < minLen; idx++)
                    {
                        if (stack[idx] != incomingStack[idx])
                            stack[idx] = StackValue.Unknown;
                    }
                    if (savedLocals.TryGetValue(op.Offset, out var incomingLocals))
                        IntersectLocals(locals, incomingLocals);
                    else
                        locals.Clear();
                }
            }
            if (backwardBranchTargets.Contains(op.Offset))
                locals.Clear();

            flowUnreachable = false;

            switch (op.Code)
            {
                case ILOpCode.Nop:
                case ILOpCode.Break:
                case ILOpCode.Tail:
                case ILOpCode.Constrained:
                case ILOpCode.Readonly:
                case ILOpCode.Unaligned:
                case ILOpCode.Volatile:
                    break;

                case ILOpCode.Ldarg_0:
                    stack.Add(isDeclaredInstanceMethod ? StackValue.This : StackValue.Unknown);
                    break;
                case ILOpCode.Ldarg_s:
                case ILOpCode.Ldarg:
                    stack.Add(isDeclaredInstanceMethod && op.Operand == 0 ? StackValue.This : StackValue.Unknown);
                    break;

                case ILOpCode.Ldstr:
                {
                    var strHandle = MetadataTokens.UserStringHandle(op.Operand);
                    stack.Add(!strHandle.IsNil
                        ? StackValue.StringLiteral(reader.GetUserString(strHandle))
                        : StackValue.Unknown);
                    break;
                }

                case ILOpCode.Ldtoken:
                {
                    var th = MetadataTokens.EntityHandle(op.Operand);
                    if (th.Kind == HandleKind.TypeSpecification)
                    {
                        var decoded = reader.GetTypeSpecification((TypeSpecificationHandle)th).DecodeSignature(sigTypes, null);
                        stack.Add(StackValue.TypeToken(decoded));
                    }
                    else if (th.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference)
                    {
                        stack.Add(StackValue.TypeToken(new(names.Scope(th), names.Type(th), null, null, false)));
                    }
                    else
                    {
                        stack.Add(StackValue.Unknown);
                    }
                    break;
                }

                case ILOpCode.Ldloc_0:
                case ILOpCode.Ldloc_1:
                case ILOpCode.Ldloc_2:
                case ILOpCode.Ldloc_3:
                case ILOpCode.Ldloc_s:
                case ILOpCode.Ldloc:
                {
                    var slot = op.Code switch
                    {
                        ILOpCode.Ldloc_0 => 0,
                        ILOpCode.Ldloc_1 => 1,
                        ILOpCode.Ldloc_2 => 2,
                        ILOpCode.Ldloc_3 => 3,
                        _ => op.Operand
                    };
                    stack.Add(!addressTakenLocals.Contains(slot) && locals.TryGetValue(slot, out var localVal)
                        ? localVal
                        : StackValue.Unknown);
                    break;
                }

                case ILOpCode.Stloc_0:
                case ILOpCode.Stloc_1:
                case ILOpCode.Stloc_2:
                case ILOpCode.Stloc_3:
                case ILOpCode.Stloc_s:
                case ILOpCode.Stloc:
                {
                    var slot = op.Code switch
                    {
                        ILOpCode.Stloc_0 => 0,
                        ILOpCode.Stloc_1 => 1,
                        ILOpCode.Stloc_2 => 2,
                        ILOpCode.Stloc_3 => 3,
                        _ => op.Operand
                    };
                    var value = Pop();
                    if (!addressTakenLocals.Contains(slot) && value.Kind is StackValueKind.StringLiteral or StackValueKind.TypeOf)
                        locals[slot] = value;
                    else
                        locals.Remove(slot);
                    break;
                }

                case ILOpCode.Dup:
                    stack.Add(stack.Count > 0 ? stack[^1] : StackValue.Unknown);
                    break;

                case ILOpCode.Call:
                case ILOpCode.Callvirt:
                case ILOpCode.Newobj:
                {
                    var targetHandle = MetadataTokens.EntityHandle(op.Operand);
                    var target = names.Method(targetHandle);
                    var hasSig = TryDecodeMethodSignature(reader, sigTypes, targetHandle, out var callSig);
                    var paramCount = hasSig ? callSig.ParameterTypes.Length : 0;
                    var hasThis = hasSig && callSig.Header.IsInstance && op.Code != ILOpCode.Newobj;
                    var popCount = paramCount + (hasThis ? 1 : 0);
                    var popped = new StackValue[popCount];
                    for (var p = popCount - 1; p >= 0; p--)
                        popped[p] = Pop();
                    var argOffset = hasThis ? 1 : 0;

                    // Decorator delegation tracking: instance calls on non-this receiver (excludes base.Foo(), this.Foo(), and static calls).
                    if (rawMethodName is not (".ctor" or ".cctor")
                        && target.Member != ".ctor"
                        && op.Code != ILOpCode.Newobj
                        && hasThis
                        && popped[0].Kind != StackValueKind.This)
                    {
                        var ownerKey = (ownerAssembly, ownerType);
                        if (!delegatedCallsByType.TryGetValue(ownerKey, out var byTarget))
                        {
                            byTarget = [];
                            delegatedCallsByType[ownerKey] = byTarget;
                        }
                        var targetKey = (target.Assembly, target.Type);
                        if (!byTarget.TryGetValue(targetKey, out var members))
                        {
                            members = new(StringComparer.Ordinal);
                            byTarget[targetKey] = members;
                        }
                        members.Add(target.Member);
                    }

                    if (CreatesItsTypeArgument.Contains(target.Member) && targetHandle.Kind == HandleKind.MethodSpecification)
                        createdByFramework.UnionWith(reader.GetMethodSpecification((MethodSpecificationHandle)targetHandle).DecodeSignature(sigTypes, null).Select(static type => (type.Assembly, StripGenericArgs(type.Name))));

                    // DI registration detection.
                    if (hasSig && TryParseDiLifetime(target.Type, target.Member) is { } lifetime)
                    {
                        RecordDiRegistration(reader, sigTypes, targetHandle, target.Member, callSig,
                            popped, argOffset, callerLocation, op.Offset, lifetime, registrations);
                    }

                    // Gate / feature-flag call detection.
                    var fullTarget = target.Type + "." + target.Member;
                    if (hasSig && MatchesAny(fullTarget, allGatePatterns))
                    {
                        var literal = ExtractGateStringKey(callSig, popped, argOffset);
                        if (literal is not null)
                            gates.Add(new(callerLocation, callerToken, op.Offset, target.Type, target.Member, literal));
                    }

                    // Push return value.
                    if (target.Type == "System.Type" && target.Member == "GetTypeFromHandle"
                        && paramCount == 1 && popped[argOffset].Kind == StackValueKind.TypeToken)
                    {
                        stack.Add(StackValue.TypeOf(popped[argOffset].TypeValue));
                    }
                    else if (op.Code == ILOpCode.Newobj || (hasSig && !callSig.ReturnType.IsVoid))
                    {
                        stack.Add(StackValue.Unknown);
                    }
                    break;
                }

                case ILOpCode.Calli:
                {
                    var sigHandle = MetadataTokens.StandaloneSignatureHandle(op.Operand);
                    if (!sigHandle.IsNil)
                    {
                        var sig = reader.GetStandaloneSignature(sigHandle).DecodeMethodSignature(sigTypes, null);
                        PopMany(1 + sig.ParameterTypes.Length + (sig.Header.IsInstance ? 1 : 0));
                        if (!sig.ReturnType.IsVoid) stack.Add(StackValue.Unknown);
                    }
                    else
                    {
                        stack.Clear();
                    }
                    break;
                }

                case ILOpCode.Br:
                case ILOpCode.Br_s:
                    if (op.Operand > op.Offset)
                        MergeBranchTarget(op.Operand, stack, locals);
                    stack.Clear();
                    flowUnreachable = true;
                    break;

                case ILOpCode.Leave:
                case ILOpCode.Leave_s:
                    stack.Clear();
                    if (op.Operand > op.Offset)
                        MergeBranchTarget(op.Operand, stack, locals);
                    flowUnreachable = true;
                    break;

                case ILOpCode.Brtrue:
                case ILOpCode.Brtrue_s:
                case ILOpCode.Brfalse:
                case ILOpCode.Brfalse_s:
                    Pop();
                    if (op.Operand > op.Offset)
                        MergeBranchTarget(op.Operand, stack, locals);
                    break;

                case ILOpCode.Switch:
                    Pop();
                    if (op.Targets is { } switchTargets)
                    {
                        foreach (var target in switchTargets)
                            if (target > op.Offset)
                                MergeBranchTarget(target, stack, locals);
                    }
                    break;

                case ILOpCode.Beq:
                case ILOpCode.Beq_s:
                case ILOpCode.Bge:
                case ILOpCode.Bge_s:
                case ILOpCode.Bge_un:
                case ILOpCode.Bge_un_s:
                case ILOpCode.Bgt:
                case ILOpCode.Bgt_s:
                case ILOpCode.Bgt_un:
                case ILOpCode.Bgt_un_s:
                case ILOpCode.Ble:
                case ILOpCode.Ble_s:
                case ILOpCode.Ble_un:
                case ILOpCode.Ble_un_s:
                case ILOpCode.Blt:
                case ILOpCode.Blt_s:
                case ILOpCode.Blt_un:
                case ILOpCode.Blt_un_s:
                case ILOpCode.Bne_un:
                case ILOpCode.Bne_un_s:
                    PopMany(2);
                    if (op.Operand > op.Offset)
                        MergeBranchTarget(op.Operand, stack, locals);
                    break;

                case ILOpCode.Ret:
                case ILOpCode.Throw:
                case ILOpCode.Rethrow:
                case ILOpCode.Endfinally:
                case ILOpCode.Endfilter:
                case ILOpCode.Jmp:
                    stack.Clear();
                    flowUnreachable = true;
                    break;

                default:
                {
                    var (pops, pushes) = IlReader.StackEffect(op.Code);
                    PopMany(pops);
                    for (var k = 0; k < pushes; k++)
                        stack.Add(StackValue.Unknown);
                    break;
                }
            }
        }
    }

    private static void RecordDiRegistration(
        MetadataReader reader,
        TypeArgSignatureProvider sigTypes,
        EntityHandle targetHandle,
        string methodName,
        MethodSignature<DecodedType> callSig,
        StackValue[] popped,
        int argOffset,
        string callerLocation,
        int ilOffset,
        string lifetime,
        List<DiRegistrationEntry> registrations)
    {
        var hasFactoryParam = callSig.ParameterTypes.Any(p => IsFactoryDelegateType(p.Name));
        // The first parameter that takes an object takes the key.
        var key = !methodName.Contains("Keyed", StringComparison.Ordinal) ? null
            : callSig.ParameterTypes.Zip(popped.Skip(argOffset)).FirstOrDefault(static p => p.First.Name == "Object").Second is { Kind: StackValueKind.StringLiteral } literal
                ? $"\"{literal.StringValue}\"" : SomeKey;

        if (targetHandle.Kind == HandleKind.MethodSpecification)
        {
            var spec = reader.GetMethodSpecification((MethodSpecificationHandle)targetHandle);
            var typeArgs = spec.DecodeSignature(sigTypes, null);
            if (typeArgs.Length >= 2)
            {
                registrations.Add(new(
                    new(callerLocation, ilOffset, lifetime, typeArgs[0].Name, typeArgs[1].Name),
                    typeArgs[0].Assembly, typeArgs[1].Assembly, IsConstructedByDi: !hasFactoryParam, key));
            }
            else if (typeArgs.Length == 1)
            {
                if (hasFactoryParam)
                {
                    registrations.Add(new(
                        new(callerLocation, ilOffset, lifetime, typeArgs[0].Name, FactoryImplementationMarker),
                        typeArgs[0].Assembly, "", IsConstructedByDi: false, key));
                }
                else if (callSig.ParameterTypes.Any(p => p.Name == "!!0"))
                {
                    registrations.Add(new(
                        new(callerLocation, ilOffset, lifetime, typeArgs[0].Name, InstanceImplementationMarker),
                        typeArgs[0].Assembly, "", IsConstructedByDi: false, key));
                }
                else
                {
                    registrations.Add(new(
                        new(callerLocation, ilOffset, lifetime, typeArgs[0].Name, typeArgs[0].Name),
                        typeArgs[0].Assembly, typeArgs[0].Assembly, IsConstructedByDi: true, key));
                }
            }
            return;
        }

        // Non-generic overload: match System.Type parameter positions on the evaluation stack.
        var typeParamIndices = new List<int>(2);
        for (var p = 0; p < callSig.ParameterTypes.Length; p++)
        {
            if (callSig.ParameterTypes[p].Name == "System.Type")
                typeParamIndices.Add(p);
        }

        if (typeParamIndices.Count >= 2)
        {
            var svcVal = popped[argOffset + typeParamIndices[0]];
            var implVal = popped[argOffset + typeParamIndices[1]];
            if (svcVal.Kind == StackValueKind.TypeOf && implVal.Kind == StackValueKind.TypeOf)
            {
                registrations.Add(new(
                    new(callerLocation, ilOffset, lifetime, svcVal.TypeValue.Name, implVal.TypeValue.Name),
                    svcVal.TypeValue.Assembly, implVal.TypeValue.Assembly, IsConstructedByDi: !hasFactoryParam, key));
            }
            return;
        }

        if (typeParamIndices.Count == 1)
        {
            var svcVal = popped[argOffset + typeParamIndices[0]];
            if (svcVal.Kind != StackValueKind.TypeOf) return;

            if (hasFactoryParam)
            {
                registrations.Add(new(
                    new(callerLocation, ilOffset, lifetime, svcVal.TypeValue.Name, FactoryImplementationMarker),
                    svcVal.TypeValue.Assembly, "", IsConstructedByDi: false, key));
                return;
            }

            var isKeyed = methodName.Contains("Keyed", StringComparison.Ordinal);
            var objectParamCount = callSig.ParameterTypes.Count(p => p.Name == "Object");
            var isInstanceOverload = (!isKeyed && objectParamCount >= 1) || (isKeyed && objectParamCount >= 2);
            if (isInstanceOverload)
            {
                registrations.Add(new(
                    new(callerLocation, ilOffset, lifetime, svcVal.TypeValue.Name, InstanceImplementationMarker),
                    svcVal.TypeValue.Assembly, "", IsConstructedByDi: false, key));
                return;
            }

            registrations.Add(new(
                new(callerLocation, ilOffset, lifetime, svcVal.TypeValue.Name, svcVal.TypeValue.Name),
                svcVal.TypeValue.Assembly, svcVal.TypeValue.Assembly, IsConstructedByDi: true, key));
        }
    }

    private static string? ExtractGateStringKey(MethodSignature<DecodedType> callSig, StackValue[] popped, int argOffset)
    {
        for (var p = 0; p < callSig.ParameterTypes.Length; p++)
        {
            if (callSig.ParameterTypes[p].Name == "String"
                && popped[argOffset + p].Kind == StackValueKind.StringLiteral)
            {
                return popped[argOffset + p].StringValue;
            }
        }
        for (var p = 0; p < callSig.ParameterTypes.Length; p++)
        {
            if (popped[argOffset + p].Kind == StackValueKind.StringLiteral)
                return popped[argOffset + p].StringValue;
        }
        return null;
    }

    private static bool TryDecodeMethodSignature(
        MetadataReader reader,
        TypeArgSignatureProvider sigTypes,
        EntityHandle handle,
        out MethodSignature<DecodedType> signature)
    {
        if (handle.Kind == HandleKind.MethodSpecification)
            handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;

        if (handle.Kind == HandleKind.MethodDefinition)
        {
            signature = reader.GetMethodDefinition((MethodDefinitionHandle)handle).DecodeSignature(sigTypes, null);
            return true;
        }
        if (handle.Kind == HandleKind.MemberReference)
        {
            var member = reader.GetMemberReference((MemberReferenceHandle)handle);
            if (member.GetKind() == MemberReferenceKind.Method)
            {
                signature = member.DecodeMethodSignature(sigTypes, null);
                return true;
            }
        }
        signature = default;
        return false;
    }

    private static void IntersectLocals(Dictionary<int, StackValue> target, Dictionary<int, StackValue> other)
    {
        if (target.Count == 0) return;
        List<int>? toRemove = null;
        foreach (var (slot, value) in target)
        {
            if (!other.TryGetValue(slot, out var otherValue) || value != otherValue)
                (toRemove ??= []).Add(slot);
        }
        if (toRemove is not null)
        {
            foreach (var slot in toRemove)
                target.Remove(slot);
        }
    }

    private static bool IsBranchOpCode(ILOpCode code) => code is
        ILOpCode.Br or ILOpCode.Br_s or ILOpCode.Brfalse or ILOpCode.Brfalse_s or ILOpCode.Brtrue or ILOpCode.Brtrue_s
        or ILOpCode.Beq or ILOpCode.Beq_s or ILOpCode.Bge or ILOpCode.Bge_s or ILOpCode.Bge_un or ILOpCode.Bge_un_s
        or ILOpCode.Bgt or ILOpCode.Bgt_s or ILOpCode.Bgt_un or ILOpCode.Bgt_un_s
        or ILOpCode.Ble or ILOpCode.Ble_s or ILOpCode.Ble_un or ILOpCode.Ble_un_s
        or ILOpCode.Blt or ILOpCode.Blt_s or ILOpCode.Blt_un or ILOpCode.Blt_un_s
        or ILOpCode.Bne_un or ILOpCode.Bne_un_s
        or ILOpCode.Leave or ILOpCode.Leave_s;

    private static bool IsFactoryDelegateType(string typeName)
        => typeName.StartsWith("System.Func`", StringComparison.Ordinal);

    private static IReadOnlyList<UnreachableMethod> ComputeUnreachable(
        StaticCallGraph graph,
        Dictionary<(string Assembly, string Type), TypeShapeInfo> typeInfosByKey,
        IReadOnlyList<(MethodId Declared, MethodId Body)> explicitOverrides,
        HashSet<MethodId> attributeConstructors,
        HashSet<(string Assembly, string Type)> generatedTypes,
        HashSet<MethodId> generatedAccessors,
        HashSet<MethodId> implicitConstructors,
        IReadOnlyList<DiRegistrationEntry> registrations,
        HashSet<(string Assembly, string Type)> createdByFramework,
        IReadOnlyList<string> entryPatterns,
        string? typeFilter,
        Func<MethodId, SourceLocation?> locate)
    {
        var reachable = new HashSet<MethodId>();
        var reachableTypes = new HashSet<(string Assembly, string Type)>();
        var queue = new Queue<MethodId>();
        var registeredImplKeys = registrations
            .Where(r => r.IsConstructedByDi)
            .Select(r => (r.ImplementationAssembly, StripGenericArgs(r.Report.ImplementationType)))
            .ToHashSet();

        var methodsByType = graph.Methods.Values.GroupBy(m => (m.Id.Assembly, m.Id.Type))
            .ToDictionary(g => g.Key, g => g.ToArray());

        void Enqueue(MethodId id)
        {
            if (!reachable.Add(id)) return;
            queue.Enqueue(id);
            if (reachableTypes.Add((id.Assembly, id.Type)) && methodsByType.TryGetValue((id.Assembly, id.Type), out var typeMethods))
            {
                foreach (var sibling in typeMethods)
                {
                    // A serializer calls the constructor that is marked for it, whoever else creates the type.
                    if (sibling.Id.Name == ".cctor"
                        || sibling.Attributes.HasFlag(MethodAttributes.Virtual)
                        || sibling.CustomAttributes.Any(static a => a.EndsWith(".JsonConstructorAttribute", StringComparison.Ordinal)))
                        Enqueue(sibling.Id);
                }
            }
        }

        // Seed roots: entry points, externally accessible methods on public types, DI-registered ctors, test/initializer attributes, and --entry globs.
        foreach (var node in graph.Methods.Values)
        {
            if (graph.EntryPoints.Contains(node.Id))
            {
                Enqueue(node.Id);
                continue;
            }
            if (attributeConstructors.Contains(node.Id))
            {
                Enqueue(node.Id);
                continue;
            }
            if (node.Id.Name == ".ctor" && registeredImplKeys.Contains((node.Id.Assembly, node.Id.Type)))
            {
                Enqueue(node.Id);
                continue;
            }
            if (createdByFramework.Contains((node.Id.Assembly, node.Id.Type)) && (node.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public)
            {
                Enqueue(node.Id);
                continue;
            }
            if (node.CustomAttributes.Any(a => EntryAttributes.Contains(a)))
            {
                Enqueue(node.Id);
                continue;
            }
            if (entryPatterns.Count > 0 && (MatchesAny(node.Id.DisplayName, entryPatterns) || MatchesAny(node.Id.Type, entryPatterns)))
            {
                Enqueue(node.Id);
                continue;
            }
            var access = node.Attributes & MethodAttributes.MemberAccessMask;
            var methodExposed = access is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;
            if (methodExposed && typeInfosByKey.TryGetValue((node.Id.Assembly, node.Id.Type), out var info) && info.IsPubliclyVisible)
            {
                Enqueue(node.Id);
            }
        }

        // Index virtual/interface implementations by (ParentAssembly, ParentType, Name, ParamSig) across transitive ancestors
        // and explicit MethodImpl declarations so calling a base/interface method reaches concrete overrides.
        // Also index by (ParentAssembly, ParentType, Name) so generic interface/base signatures containing `!n` match
        // concrete closed-type implementations (e.g. IHandler<T>.Handle(Envelope<T>) -> OrderHandler.Handle(Envelope<Order>)).
        var overridesByBaseMethod = new Dictionary<(string ParentAssembly, string ParentType, string Name, string ParamSig), List<MethodId>>();
        var overridesByBaseName = new Dictionary<(string ParentAssembly, string ParentType, string Name), List<MethodId>>();
        void AddOverride(string parentAssembly, string parentType, string name, string paramSig, MethodId implId)
        {
            var key = (parentAssembly, parentType, name, paramSig);
            if (!overridesByBaseMethod.TryGetValue(key, out var list))
            {
                list = [];
                overridesByBaseMethod[key] = list;
            }
            list.Add(implId);

            var nameKey = (parentAssembly, parentType, name);
            if (!overridesByBaseName.TryGetValue(nameKey, out var byName))
            {
                byName = [];
                overridesByBaseName[nameKey] = byName;
            }
            byName.Add(implId);
        }

        foreach (var (key, info) in typeInfosByKey)
        {
            if (!methodsByType.TryGetValue(key, out var implMethods)) continue;
            var ancestors = new HashSet<(string Assembly, string Type)>();
            var walk = new Queue<(string Assembly, string Type)>();
            foreach (var p in info.BaseAndInterfaces)
                if (ancestors.Add(p)) walk.Enqueue(p);
            while (walk.Count > 0)
            {
                var current = walk.Dequeue();
                if (!typeInfosByKey.TryGetValue(current, out var parentInfo)) continue;
                foreach (var next in parentInfo.BaseAndInterfaces)
                    if (ancestors.Add(next)) walk.Enqueue(next);
            }
            foreach (var (parentAsm, parentType) in ancestors)
            {
                foreach (var method in implMethods)
                {
                    if (!method.Attributes.HasFlag(MethodAttributes.Virtual)) continue;
                    AddOverride(parentAsm, parentType, method.Id.Name, method.Id.ParameterSignature, method.Id);
                }
            }
        }
        foreach (var (declared, body) in explicitOverrides)
            AddOverride(declared.Assembly, declared.Type, declared.Name, declared.ParameterSignature, body);

        var used = new HashSet<(string Assembly, string Type)>();
        while (queue.Count > 0 || EnqueueConstructorsNobodyCalls())
        {
            var currentId = queue.Dequeue();
            if (!graph.Methods.TryGetValue(currentId, out var node)) continue;

            foreach (var callee in node.Callees)
            {
                Enqueue(callee);
                if (callee.Name != ".ctor" && (callee.Assembly, callee.Type) != (currentId.Assembly, currentId.Type)
                    && graph.Methods.TryGetValue(callee, out var target) && !target.Attributes.HasFlag(MethodAttributes.Static))
                    used.Add((callee.Assembly, callee.Type));
            }

            if (overridesByBaseMethod.TryGetValue((currentId.Assembly, currentId.Type, currentId.Name, currentId.ParameterSignature), out var impls))
            {
                foreach (var impl in impls)
                    Enqueue(impl);
            }

            if (currentId.ParameterSignature.Contains('!', StringComparison.Ordinal)
                && overridesByBaseName.TryGetValue((currentId.Assembly, currentId.Type, currentId.Name), out var genericImpls))
            {
                foreach (var impl in genericImpls)
                    if (GenericSignatureMatches(currentId.ParameterSignature, impl.ParameterSignature))
                        Enqueue(impl);
            }
        }

        // The code uses an instance, and no constructor that it can reach made one. Then JSON, Entity Framework or other
        // reflection did, with one of these.
        bool EnqueueConstructorsNobodyCalls()
        {
            foreach (var type in used)
            {
                var constructors = methodsByType[type].Where(static m => m.Id.Name == ".ctor").Select(static m => m.Id).ToArray();
                if (!constructors.Any(reachable.Contains)) Array.ForEach(constructors, Enqueue);
            }
            used.Clear();
            return queue.Count > 0;
        }

        var results = new List<UnreachableMethod>();
        foreach (var node in graph.Methods.Values
            .Where(m => !m.IsCompilerGenerated && m.HasBody && !reachable.Contains(m.Id))
            .Where(m => !generatedTypes.Contains((m.Id.Assembly, m.Id.Type))
                && !generatedAccessors.Contains(m.Id)
                // Nobody wrote it, so it says something only where nobody uses the class.
                && !(implicitConstructors.Contains(m.Id) && reachableTypes.Contains((m.Id.Assembly, m.Id.Type)))
                && !m.CustomAttributes.Contains("System.Runtime.CompilerServices.CompilerGeneratedAttribute")
                && !m.CustomAttributes.Contains("System.CodeDom.Compiler.GeneratedCodeAttribute"))
            .Where(m => m.Id.Name is not (".cctor" or "Finalize" or "<Clone>$"))
            .Where(m => !m.Attributes.HasFlag(MethodAttributes.Virtual))
            .Where(m => MatchesTypeFilter(m.Id.Type, typeFilter))
            .OrderBy(m => m.Id.Assembly, StringComparer.Ordinal)
            .ThenBy(m => m.Id.Type, StringComparer.Ordinal)
            .ThenBy(m => m.Id.Name, StringComparer.Ordinal)
            .ThenBy(m => m.Id.ParameterSignature, StringComparer.Ordinal)
            .ThenBy(m => m.Id.ReturnType, StringComparer.Ordinal))
        {
            var access = node.Attributes & MethodAttributes.MemberAccessMask;
            var visibility = access switch
            {
                MethodAttributes.Private => "private",
                MethodAttributes.Assembly => "internal",
                MethodAttributes.FamANDAssem => "private-protected",
                MethodAttributes.Family => "protected",
                MethodAttributes.FamORAssem => "protected-internal",
                MethodAttributes.Public => "public-in-nonpublic-type",
                _ => "non-public"
            };
            results.Add(new(node.Id.Assembly, node.Id.Type, node.Id.Name, node.Id.FullDisplayName, node.Token, visibility) { Location = locate(node.Id) });
        }

        return results;
    }

    internal static bool GenericSignatureMatches(string templateSig, string concreteSig)
    {
        if (string.Equals(templateSig, concreteSig, StringComparison.Ordinal)) return true;
        var (templatePrefix, templateArgs) = SplitGenericArityPrefix(templateSig);
        var (concretePrefix, concreteArgs) = SplitGenericArityPrefix(concreteSig);
        if (!string.Equals(templatePrefix, concretePrefix, StringComparison.Ordinal)) return false;

        var tParams = SplitTopLevel(templateArgs, ',');
        var cParams = SplitTopLevel(concreteArgs, ',');
        if (tParams.Count != cParams.Count) return false;

        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < tParams.Count; i++)
            if (!TypeMatches(tParams[i], cParams[i], bindings))
                return false;
        return true;
    }

    private static (string Prefix, string Args) SplitGenericArityPrefix(string sig)
    {
        if (sig.StartsWith('<') && sig.IndexOf(">:", StringComparison.Ordinal) is var end and > 0)
            return (sig[..(end + 2)], sig[(end + 2)..]);
        return ("", sig);
    }

    private static List<string> SplitTopLevel(string text, char separator)
    {
        if (text.Length == 0) return [];
        List<string> parts = [];
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is '<' or '[') depth++;
            else if (ch is '>' or ']') depth--;
            else if (ch == separator && depth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }
        parts.Add(text[start..]);
        return parts;
    }

    private static bool TryStripArraySuffix(string type, out string elementType, out int rank)
    {
        if (type.EndsWith(']'))
        {
            var open = type.LastIndexOf('[');
            if (open > 0)
            {
                var commas = 0;
                var valid = true;
                for (var i = open + 1; i < type.Length - 1; i++)
                {
                    if (type[i] == ',') commas++;
                    else { valid = false; break; }
                }
                if (valid)
                {
                    elementType = type[..open];
                    rank = commas + 1;
                    return true;
                }
            }
        }
        elementType = "";
        rank = 0;
        return false;
    }

    private static bool TypeMatches(string template, string concrete, Dictionary<string, string> bindings)
    {
        if (string.Equals(template, concrete, StringComparison.Ordinal)) return true;
        if (template.Length >= 2 && template[0] == '!' && template[1] != '!')
        {
            if (bindings.TryGetValue(template, out var bound))
                return string.Equals(bound, concrete, StringComparison.Ordinal);
            bindings[template] = concrete;
            return true;
        }
        foreach (var suffix in (ReadOnlySpan<string>)["&", "*"])
        {
            if (template.EndsWith(suffix, StringComparison.Ordinal))
                return concrete.EndsWith(suffix, StringComparison.Ordinal)
                    && TypeMatches(template[..^suffix.Length], concrete[..^suffix.Length], bindings);
        }
        if (TryStripArraySuffix(template, out var tElem, out var tRank))
        {
            return TryStripArraySuffix(concrete, out var cElem, out var cRank)
                && tRank == cRank
                && TypeMatches(tElem, cElem, bindings);
        }

        var tSegments = SplitTopLevel(template, '+');
        var cSegments = SplitTopLevel(concrete, '+');
        if (tSegments.Count > 1 || cSegments.Count > 1)
        {
            if (tSegments.Count != cSegments.Count) return false;
            for (var i = 0; i < tSegments.Count; i++)
                if (!TypeMatches(tSegments[i], cSegments[i], bindings))
                    return false;
            return true;
        }

        var tOpen = template.IndexOf('<');
        if (tOpen > 0 && template.EndsWith('>'))
        {
            var cOpen = concrete.IndexOf('<');
            if (cOpen != tOpen || !concrete.EndsWith('>')
                || !template.AsSpan(0, tOpen).SequenceEqual(concrete.AsSpan(0, cOpen)))
                return false;
            var tArgs = SplitTopLevel(template[(tOpen + 1)..^1], ',');
            var cArgs = SplitTopLevel(concrete[(cOpen + 1)..^1], ',');
            if (tArgs.Count != cArgs.Count) return false;
            for (var i = 0; i < tArgs.Count; i++)
                if (!TypeMatches(tArgs[i], cArgs[i], bindings))
                    return false;
            return true;
        }
        return false;
    }

    private static (IReadOnlyList<CaptiveDependency> Captive, IReadOnlyList<DependencyCycle> Cycles) AnalyzeDiWiring(
        Dictionary<(string Assembly, string Type), TypeShapeInfo> typeInfosByKey,
        IReadOnlyList<DiRegistrationEntry> registrations,
        string? typeFilter)
    {
        // Map (ServiceAssembly, ServiceType) -> registered implementations & lifetimes.
        var regsByService = new Dictionary<(string Assembly, string Type), List<DiRegistrationEntry>>();
        foreach (var entry in registrations)
        {
            var key = (entry.ServiceAssembly, entry.Report.ServiceType);
            if (!regsByService.TryGetValue(key, out var list))
            {
                list = [];
                regsByService[key] = list;
            }
            if (!list.Any(r => r.ImplementationAssembly == entry.ImplementationAssembly
                && r.Report.ImplementationType == entry.Report.ImplementationType
                && r.Report.Lifetime == entry.Report.Lifetime
                && r.IsConstructedByDi == entry.IsConstructedByDi
                && r.Key == entry.Key))
            {
                list.Add(entry);
            }
        }

        // What the container hands to a parameter: the services of the key in its [FromKeyedServices], else the ones without a key.
        // That is nothing for a service that is registered only otherwise, and null for one that is registered nowhere here.
        List<DiRegistrationEntry>? RegistrationsFor(string assembly, string type, string? serviceKey)
        {
            List<DiRegistrationEntry>? Of(string service) => regsByService.GetValueOrDefault((assembly, service))
                ?.FindAll(r => r.Key == serviceKey || r.Key is not null && serviceKey is not null && (r.Key == SomeKey || serviceKey == SomeKey));
            return Of(type) is { Count: > 0 } exact ? exact : Of(StripGenericArgs(type)) ?? Of(type);
        }

        var collidingTypeNames = typeInfosByKey.Keys
            .GroupBy(k => k.Type, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);

        string FormatCtorNode((string Assembly, string Type) key)
            => collidingTypeNames.Contains(key.Type) ? $"{key.Type} ({key.Assembly})" : key.Type;

        static string ExtractTypeFromNode(string formatted)
        {
            var suffix = formatted.LastIndexOf(" (", StringComparison.Ordinal);
            return suffix > 0 && formatted.EndsWith(')') ? formatted[..suffix] : formatted;
        }

        // Constructor graph over concrete types (resolving service parameters via DI registrations when known).
        var ctorEdges = new List<(string From, string To)>();
        var ctorNodes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (key, info) in typeInfosByKey)
        {
            if (info.IsAbstractOrInterface || info.Constructors.Count == 0) continue;
            var fromNode = FormatCtorNode(key);
            ctorNodes.Add(fromNode);
            // Select the constructor with the most parameters (standard DI greedy constructor selection).
            var selectedCtor = info.Constructors.OrderByDescending(c => c.Count).First();
            foreach (var (paramAsm, paramType, elemAsm, elemType, serviceKey) in selectedCtor)
            {
                var depAsm = elemType is not null ? elemAsm! : paramAsm;
                var depType = elemType ?? paramType;
                if (RegistrationsFor(depAsm, depType, serviceKey) is { } impls)
                {
                    foreach (var impl in impls)
                    {
                        if (!impl.IsConstructedByDi) continue;
                        var implKey = ResolveTypeKey(typeInfosByKey, impl.ImplementationAssembly, impl.Report.ImplementationType);
                        var implNode = FormatCtorNode(implKey);
                        ctorNodes.Add(implNode);
                        ctorEdges.Add((fromNode, implNode));
                    }
                }
                else if (TryGetTypeInfo(typeInfosByKey, depAsm, depType, out _))
                {
                    var depKey = ResolveTypeKey(typeInfosByKey, depAsm, depType);
                    var depNode = FormatCtorNode(depKey);
                    ctorNodes.Add(depNode);
                    // A copy constructor and a linked list take their own type. Only a registered one is a cycle for the container.
                    if (depNode != fromNode) ctorEdges.Add((fromNode, depNode));
                }
            }
        }

        var cycles = LayersInspector.FindCycles("constructor", ctorNodes, ctorEdges, includeSelfLoops: true)
            .Where(c => c.Nodes.Any(n => MatchesTypeFilter(ExtractTypeFromNode(n), typeFilter)))
            .ToArray();

        // Captive dependency BFS from each DI-constructed registered Singleton.
        var captives = new List<CaptiveDependency>();
        var seenCaptives = new HashSet<(string SingletonAsm, string SingletonImpl, string CapturedAsm, string CapturedService, string CapturedLifetime)>();

        foreach (var singleton in registrations
            .Where(r => r.Report.Lifetime == "singleton" && r.IsConstructedByDi)
            .Where(r => MatchesTypeFilter(r.Report.ImplementationType, typeFilter) || MatchesTypeFilter(r.Report.ServiceType, typeFilter))
            .OrderBy(r => r.Report.ServiceType, StringComparer.Ordinal)
            .ThenBy(r => r.Report.ImplementationType, StringComparer.Ordinal))
        {
            var rootKey = (singleton.ImplementationAssembly, singleton.Report.ImplementationType);
            var visited = new HashSet<(string Assembly, string Type)> { rootKey };
            var queue = new Queue<((string Assembly, string Type) ImplKey, IReadOnlyList<string> Chain)>();
            queue.Enqueue((rootKey, [singleton.Report.ImplementationType]));

            while (queue.Count > 0)
            {
                var (currentImpl, chain) = queue.Dequeue();
                if (!TryGetTypeInfo(typeInfosByKey, currentImpl.Assembly, currentImpl.Type, out var info) || info.Constructors.Count == 0) continue;
                var selectedCtor = info.Constructors.OrderByDescending(c => c.Count).First();

                foreach (var (paramAsm, paramType, elemAsm, elemType, serviceKey) in selectedCtor)
                {
                    var depAsm = elemType is not null ? elemAsm! : paramAsm;
                    var depService = elemType ?? paramType;
                    if (RegistrationsFor(depAsm, depService, serviceKey) is { } depRegs)
                    {
                        foreach (var depEntry in depRegs)
                        {
                            var depReg = depEntry.Report;
                            string[] nextChain = [.. chain, depReg.ServiceType == depReg.ImplementationType
                                ? depReg.ImplementationType
                                : $"{depReg.ServiceType} ({depReg.ImplementationType})"];

                            if (depReg.Lifetime is "scoped" or "transient")
                            {
                                if (seenCaptives.Add((singleton.ImplementationAssembly, singleton.Report.ImplementationType,
                                    depEntry.ServiceAssembly, depReg.ServiceType, depReg.Lifetime)))
                                {
                                    captives.Add(new(singleton.Report.ServiceType, singleton.Report.ImplementationType,
                                        depReg.ServiceType, depReg.Lifetime, nextChain));
                                }
                            }
                            else if (depEntry.IsConstructedByDi && visited.Add((depEntry.ImplementationAssembly, depReg.ImplementationType)))
                            {
                                queue.Enqueue(((depEntry.ImplementationAssembly, depReg.ImplementationType), nextChain));
                            }
                        }
                    }
                    else if (TryGetTypeInfo(typeInfosByKey, depAsm, depService, out _) && visited.Add((depAsm, depService)))
                    {
                        queue.Enqueue(((depAsm, depService), [.. chain, depService]));
                    }
                }
            }
        }

        return (captives.OrderBy(c => c.SingletonImplementation, StringComparer.Ordinal)
            .ThenBy(c => c.CapturedService, StringComparer.Ordinal).ToArray(), cycles);
    }

    private static IReadOnlyList<DecoratorShape> DetectDecorators(
        Dictionary<(string Assembly, string Type), TypeShapeInfo> typeInfosByKey,
        Dictionary<(string Assembly, string Type), Dictionary<(string Assembly, string Type), HashSet<string>>> delegatedCallsByType,
        string? typeFilter)
    {
        var decorators = new List<DecoratorShape>();
        foreach (var (key, info) in typeInfosByKey
            .OrderBy(kv => kv.Key.Assembly, StringComparer.Ordinal)
            .ThenBy(kv => kv.Key.Type, StringComparer.Ordinal))
        {
            if (info.IsAbstractOrInterface || !MatchesTypeFilter(key.Type, typeFilter)) continue;
            if (!delegatedCallsByType.TryGetValue(key, out var callsByTarget)) continue;

            foreach (var parent in info.BaseAndInterfaces.Distinct()
                .OrderBy(p => p.Type, StringComparer.Ordinal)
                .ThenBy(p => p.Assembly, StringComparer.Ordinal))
            {
                if (!callsByTarget.TryGetValue(parent, out var delegated) || delegated.Count == 0) continue;

                // Match direct field (decorator) or collection field (composite) of the same parent/interface type.
                var directField = info.InstanceFields.FirstOrDefault(f =>
                    f.FieldAssembly == parent.Assembly && StripGenericArgs(f.FieldType) == parent.Type);
                var compositeField = directField.Name is null
                    ? info.InstanceFields.FirstOrDefault(f =>
                        f.ElementType is not null && f.ElementAssembly == parent.Assembly && StripGenericArgs(f.ElementType) == parent.Type)
                    : default;

                var matchedField = directField.Name is not null ? directField : compositeField;
                if (matchedField.Name is null) continue;

                var kind = directField.Name is not null ? "decorator" : "composite";
                var acceptedInCtor = info.Constructors.Any(ctor => ctor.Any(p =>
                    kind == "decorator"
                        ? p.ParamAssembly == parent.Assembly && StripGenericArgs(p.ParamType) == parent.Type
                        : p.ElementType is not null && p.ElementAssembly == parent.Assembly && StripGenericArgs(p.ElementType) == parent.Type));
                if (!acceptedInCtor) continue;

                decorators.Add(new(info.Assembly, key.Type, parent.Type, kind, matchedField.Name,
                    delegated.OrderBy(m => m, StringComparer.Ordinal).ToArray()));
            }
        }
        return decorators;
    }

    private static string? TryParseDiLifetime(string declaringType, string methodName)
    {
        if (declaringType == "Microsoft.Extensions.DependencyInjection.ServiceDescriptor")
        {
            return methodName switch
            {
                "Singleton" or "KeyedSingleton" => "singleton",
                "Scoped" or "KeyedScoped" => "scoped",
                "Transient" or "KeyedTransient" => "transient",
                _ => null
            };
        }

        return methodName switch
        {
            "AddSingleton" or "TryAddSingleton" or "AddKeyedSingleton" or "TryAddKeyedSingleton" or "AddHostedService" => "singleton",
            "AddScoped" or "TryAddScoped" or "AddKeyedScoped" or "TryAddKeyedScoped" or "AddDbContext" or "AddDbContextFactory" or "AddDbContextPool" => "scoped",
            "AddTransient" or "TryAddTransient" or "AddKeyedTransient" or "TryAddKeyedTransient" or "AddHttpClient" => "transient",
            _ => null
        };
    }

    private static bool IsExternallyAccessible(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var current = handle;
        while (!current.IsNil)
        {
            var def = reader.GetTypeDefinition(current);
            var visibility = def.Attributes & TypeAttributes.VisibilityMask;
            if (visibility is not (TypeAttributes.Public or TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem))
                return false;
            current = def.GetDeclaringType();
        }
        return true;
    }

    private static bool MatchesTypeFilter(string typeName, string? filter)
        => PeMetadata.MatchesType(typeName, filter);

    private static bool MatchesAny(string value, IReadOnlyList<string> patterns)
        => patterns.Any(p => PeMetadata.MatchesGlob(value, p));

    private static bool TryGetTypeInfo(
        Dictionary<(string Assembly, string Type), TypeShapeInfo> typeInfosByKey,
        string assembly,
        string typeName,
        [NotNullWhen(true)] out TypeShapeInfo? info)
        => typeInfosByKey.TryGetValue((assembly, typeName), out info)
            || typeInfosByKey.TryGetValue((assembly, StripGenericArgs(typeName)), out info);

    private static (string Assembly, string Type) ResolveTypeKey(
        Dictionary<(string Assembly, string Type), TypeShapeInfo> typeInfosByKey,
        string assembly,
        string typeName)
    {
        if (typeInfosByKey.ContainsKey((assembly, typeName))) return (assembly, typeName);
        var bare = StripGenericArgs(typeName);
        return typeInfosByKey.ContainsKey((assembly, bare)) ? (assembly, bare) : (assembly, typeName);
    }

    private static string StripGenericArgs(string name)
    {
        if (!name.EndsWith('>')) return name;
        var depth = 0;
        for (var i = name.Length - 1; i >= 0; i--)
        {
            if (name[i] == '>') depth++;
            else if (name[i] == '<' && --depth == 0) return name[..i];
        }
        return name;
    }

    private static string ExtractTypeFromCaller(string caller)
    {
        var dot = caller.LastIndexOf('.');
        return dot > 0 ? caller[..dot] : caller;
    }

    private static bool HasGeneratedCodeInTypeChain(MetadataReader reader, MetadataNames names, TypeDefinitionHandle handle)
    {
        var current = handle;
        while (!current.IsNil)
        {
            var def = reader.GetTypeDefinition(current);
            if (HasGeneratedAttribute(reader, names, def.GetCustomAttributes()))
                return true;
            current = def.GetDeclaringType();
        }
        return false;
    }

    // The constructor of a class that has none is public, or protected in an abstract class. It sets the fields and calls
    // the base's constructor, and nothing comes after that.
    private static bool IsImplicitConstructor(MetadataReader reader, MetadataNames names, TypeDefinition type, MethodDefinition constructor, IReadOnlyList<IlOperation> operations)
        => (constructor.Attributes & MethodAttributes.MemberAccessMask) == (type.Attributes.HasFlag(TypeAttributes.Abstract) ? MethodAttributes.Family : MethodAttributes.Public)
           && operations.Where(static o => o.Code != ILOpCode.Nop).ToArray() is [.., { Code: ILOpCode.Call } last, { Code: ILOpCode.Ret }]
           && names.Method(MetadataTokens.EntityHandle(last.Operand)).Member == ".ctor"
           && type.GetMethods().Select(reader.GetMethodDefinition).Count(m => reader.StringComparer.Equals(m.Name, ".ctor") && !HasGeneratedAttribute(reader, names, m.GetCustomAttributes())) == 1;

    internal static (string Assembly, string Type)[] TypesNamedBy(CustomAttribute attribute, MetadataNames names) => TypesNamedBy(attribute, new TypeArgSignatureProvider(names));

    // Whoever reads the attribute creates the type: [assembly: RazorCompiledItem(typeof(Page), …)], [JsonConverter(typeof(Converter))].
    private static (string Assembly, string Type)[] TypesNamedBy(CustomAttribute attribute, TypeArgSignatureProvider types)
    {
        try
        {
            var value = attribute.DecodeValue(types);
            return [.. value.FixedArguments.Select(static a => a.Value).Concat(value.NamedArguments.Select(static a => a.Value)).SelectMany(TypesIn)];
        }
        catch (BadImageFormatException)
        {
            // The size of an enum is a guess (int), and a wrong one ends here.
            return [];
        }
    }

    // What [FromKeyedServices("sql")] asks for, by the number of the parameter. With null for the key it asks for a service without one.
    private static Dictionary<int, string> ServiceKeys(MetadataReader reader, MetadataNames names, TypeArgSignatureProvider types, MethodDefinition constructor)
    {
        Dictionary<int, string> keys = [];
        foreach (var parameter in constructor.GetParameters().Select(reader.GetParameter))
            foreach (var attribute in parameter.GetCustomAttributes().Select(reader.GetCustomAttribute))
                if (names.Method(attribute.Constructor).Type == "Microsoft.Extensions.DependencyInjection.FromKeyedServicesAttribute" && KeyIn(attribute) is { } key)
                    keys[parameter.SequenceNumber] = key;
        return keys;

        string? KeyIn(CustomAttribute attribute)
        {
            try
            {
                return attribute.DecodeValue(types).FixedArguments switch
                {
                    [{ Value: string key }] => $"\"{key}\"",
                    [{ Value: null }] => null,
                    _ => SomeKey
                };
            }
            catch (BadImageFormatException)
            {
                // An enum that is no int.
                return SomeKey;
            }
        }
    }

    private static IEnumerable<(string Assembly, string Type)> TypesIn(object? argument) => argument switch
    {
        DecodedType type => [(type.Assembly, type.Name)],
        ImmutableArray<CustomAttributeTypedArgument<DecodedType>> items => items.SelectMany(static item => TypesIn(item.Value)),
        _ => []
    };

    private static void CollectGeneratedAccessors(
        MetadataReader reader,
        MetadataNames names,
        CallGraphBuilder.SignatureProvider sigNames,
        TypeDefinition typeDef,
        HashSet<MethodId> generatedAccessors)
    {
        foreach (var propHandle in typeDef.GetProperties())
        {
            var prop = reader.GetPropertyDefinition(propHandle);
            // [JsonInclude] is written on a property that only the serializer reads or sets.
            if (!HasGeneratedAttribute(reader, names, prop.GetCustomAttributes())
                && !prop.GetCustomAttributes().Any(a => names.Method(reader.GetCustomAttribute(a).Constructor).Type == "System.Text.Json.Serialization.JsonIncludeAttribute")) continue;
            var accessors = prop.GetAccessors();
            if (!accessors.Getter.IsNil && CallGraphBuilder.TryResolveMethodId(reader, names, sigNames, accessors.Getter, out var getterId))
                generatedAccessors.Add(getterId);
            if (!accessors.Setter.IsNil && CallGraphBuilder.TryResolveMethodId(reader, names, sigNames, accessors.Setter, out var setterId))
                generatedAccessors.Add(setterId);
        }

        foreach (var eventHandle in typeDef.GetEvents())
        {
            var ev = reader.GetEventDefinition(eventHandle);
            if (!HasGeneratedAttribute(reader, names, ev.GetCustomAttributes())) continue;
            var accessors = ev.GetAccessors();
            if (!accessors.Adder.IsNil && CallGraphBuilder.TryResolveMethodId(reader, names, sigNames, accessors.Adder, out var adderId))
                generatedAccessors.Add(adderId);
            if (!accessors.Remover.IsNil && CallGraphBuilder.TryResolveMethodId(reader, names, sigNames, accessors.Remover, out var removerId))
                generatedAccessors.Add(removerId);
            if (!accessors.Raiser.IsNil && CallGraphBuilder.TryResolveMethodId(reader, names, sigNames, accessors.Raiser, out var raiserId))
                generatedAccessors.Add(raiserId);
        }
    }

    private static bool HasGeneratedAttribute(MetadataReader reader, MetadataNames names, CustomAttributeHandleCollection attributes)
    {
        foreach (var handle in attributes)
        {
            var typeName = names.Method(reader.GetCustomAttribute(handle).Constructor).Type;
            if (typeName is "System.CodeDom.Compiler.GeneratedCodeAttribute"
                or "System.Runtime.CompilerServices.CompilerGeneratedAttribute")
            {
                return true;
            }
        }
        return false;
    }

    private readonly record struct DecodedType(
        string Assembly,
        string Name,
        string? ElementAssembly,
        string? ElementName,
        bool IsVoid);

    private sealed class TypeArgSignatureProvider(MetadataNames names) : ISignatureTypeProvider<DecodedType, object?>, ICustomAttributeTypeProvider<DecodedType>
    {
        private static readonly HashSet<string> CollectionWrappers = new(StringComparer.Ordinal)
        {
            "System.Collections.Generic.IEnumerable`1",
            "System.Collections.Generic.IReadOnlyList`1",
            "System.Collections.Generic.IReadOnlyCollection`1",
            "System.Collections.Generic.IList`1",
            "System.Collections.Generic.ICollection`1",
            "System.Collections.Generic.List`1",
            "System.Collections.Immutable.ImmutableArray`1"
        };

        public DecodedType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
            => new(names.AssemblyName, names.GetTypeFromDefinition(reader, handle, rawTypeKind), null, null, false);

        public DecodedType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
            => new(names.Scope(handle), names.GetTypeFromReference(reader, handle, rawTypeKind), null, null, false);

        public DecodedType GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
            => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public DecodedType GetGenericInstantiation(DecodedType genericType, ImmutableArray<DecodedType> typeArguments)
        {
            var formatted = $"{genericType.Name}<{string.Join(",", typeArguments.Select(a => a.Name))}>";
            return CollectionWrappers.Contains(genericType.Name) && typeArguments.Length == 1
                ? new(genericType.Assembly, formatted, typeArguments[0].Assembly, typeArguments[0].Name, false)
                : new(genericType.Assembly, formatted, null, null, false);
        }

        public DecodedType GetSZArrayType(DecodedType elementType)
            => new(elementType.Assembly, elementType.Name + "[]", elementType.Assembly, elementType.Name, false);
        public DecodedType GetArrayType(DecodedType elementType, ArrayShape shape)
            => new(elementType.Assembly, $"{elementType.Name}[{new string(',', Math.Max(0, shape.Rank - 1))}]", elementType.Assembly, elementType.Name, false);
        public DecodedType GetByReferenceType(DecodedType elementType)
            => new(elementType.Assembly, elementType.Name + "&", elementType.ElementAssembly, elementType.ElementName, false);
        public DecodedType GetFunctionPointerType(MethodSignature<DecodedType> signature)
            => new("", "method-pointer", null, null, false);
        public DecodedType GetGenericMethodParameter(object? genericContext, int index)
            => new("", "!!" + index, null, null, false);
        public DecodedType GetGenericTypeParameter(object? genericContext, int index)
            => new("", "!" + index, null, null, false);
        public DecodedType GetModifiedType(DecodedType modifier, DecodedType unmodifiedType, bool isRequired) => unmodifiedType;
        public DecodedType GetPinnedType(DecodedType elementType) => elementType;
        public DecodedType GetPointerType(DecodedType elementType)
            => new(elementType.Assembly, elementType.Name + "*", null, null, false);
        public DecodedType GetPrimitiveType(PrimitiveTypeCode typeCode)
            => new("", typeCode.ToString(), null, null, typeCode == PrimitiveTypeCode.Void);

        public DecodedType GetSystemType() => new("", "System.Type", null, null, false);
        public bool IsSystemType(DecodedType type) => type.Name == "System.Type";
        public PrimitiveTypeCode GetUnderlyingEnumType(DecodedType type) => PrimitiveTypeCode.Int32;

        // Page, Pages+Index, Page`1[[Model, Shop]] or, from another assembly, Page, Shop.Pages, Version=1.0.0.0
        public DecodedType GetTypeFromSerializedName(string name)
        {
            var end = name.AsSpan().IndexOfAny('[', ',');
            var assembly = name[(name.LastIndexOf(']') + 1)..].Split(',');
            return new(assembly.Length > 1 ? assembly[1].Trim() : names.AssemblyName, end < 0 ? name : name[..end], null, null, false);
        }
    }
}
