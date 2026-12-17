using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RefTrace.Core;

namespace RefTrace.Metadata;

internal sealed record MethodId(string Assembly, string Type, string Name, string ParameterSignature)
{
    public string DisplayName => Type + "." + Name;
    public string FullDisplayName => ParameterSignature.Length == 0 ? $"{Type}.{Name}()" : $"{Type}.{Name}({ParameterSignature})";
}

internal sealed record MethodBodyScan(
    MethodDefinitionHandle Handle,
    string CallerLocation,
    string CallerToken,
    bool IsStateMachineBody,
    bool HasPointerLocals,
    IReadOnlyList<IlInstruction> Instructions);

internal sealed class CallGraphMethod(
    MethodId id,
    string token,
    MethodAttributes attributes,
    MethodImplAttributes implAttributes,
    string returnType,
    bool isCompilerGenerated,
    bool isAsyncVoid,
    bool hasPointerSignature,
    IReadOnlyList<string> customAttributes)
{
    public MethodId Id { get; } = id;
    public string Token { get; } = token;
    public MethodAttributes Attributes { get; } = attributes;
    public MethodImplAttributes ImplAttributes { get; } = implAttributes;
    public string ReturnType { get; } = returnType;
    public bool IsCompilerGenerated { get; } = isCompilerGenerated;
    public bool IsAsyncVoid { get; } = isAsyncVoid;
    public bool HasPointerSignature { get; } = hasPointerSignature;
    public IReadOnlyList<string> CustomAttributes { get; } = customAttributes;
    public List<MethodBodyScan> Bodies { get; } = [];
    public HashSet<MethodId> Callees { get; } = [];
    public HashSet<MethodId> Callers { get; } = [];
}

internal sealed class StaticCallGraph(
    IReadOnlyList<string> sourcePaths,
    IReadOnlyList<string> assemblies,
    int methodBodiesScanned,
    Dictionary<MethodId, CallGraphMethod> methods,
    Dictionary<(string Assembly, string Type), IReadOnlyList<string>> typeParents,
    HashSet<MethodId> entryPoints,
    Dictionary<MethodId, IReadOnlyList<string>> userStringsByMethod)
{
    public IReadOnlyList<string> SourcePaths { get; } = sourcePaths;
    public IReadOnlyList<string> Assemblies { get; } = assemblies;
    public int MethodBodiesScanned { get; } = methodBodiesScanned;
    public Dictionary<MethodId, CallGraphMethod> Methods { get; } = methods;
    public Dictionary<(string Assembly, string Type), IReadOnlyList<string>> TypeParents { get; } = typeParents;
    public HashSet<MethodId> EntryPoints { get; } = entryPoints;
    public Dictionary<MethodId, IReadOnlyList<string>> UserStringsByMethod { get; } = userStringsByMethod;
}

internal static class CallGraphBuilder
{
    private const int RuntimeAsyncImplFlag = 0x2000;

    public static StaticCallGraph Build(IReadOnlyList<(Stream Stream, string SourcePath)> inputs, bool captureUserStrings = false)
    {
        if (inputs.Count == 0)
            throw new InspectionException("invalid-argument", "Specify at least one managed DLL or EXE.");

        var sourcePaths = new List<string>(inputs.Count);
        var assemblies = new List<string>(inputs.Count);
        var methods = new Dictionary<MethodId, CallGraphMethod>();
        var typeParents = new Dictionary<(string Assembly, string Type), IReadOnlyList<string>>();
        var entryPoints = new HashSet<MethodId>();
        var userStrings = new Dictionary<MethodId, IReadOnlyList<string>>();
        var pendingEdges = new List<(MethodId Caller, MethodId Callee)>();
        var totalBodies = 0;

        foreach (var (stream, sourcePath) in inputs)
        {
            sourcePaths.Add(sourcePath);
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (!pe.HasMetadata)
                throw new InspectionException("unsupported-artifact", $"IL analysis requires a managed PE with metadata: {sourcePath}");
            var reader = pe.GetMetadataReader();
            if (!reader.IsAssembly)
                throw new InspectionException("unsupported-artifact", $"Expected an assembly manifest: {sourcePath}");

            var names = new MetadataNames(reader);
            var collector = new TypeCollector(reader, names);
            var stateMachines = MetadataOwners.StateMachineOwners(reader, names);
            assemblies.Add(names.AssemblyName);

            var entryPointToken = pe.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress ?? 0;

            var handleToMethodId = new Dictionary<MethodDefinitionHandle, MethodId>();

            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var typeDef = reader.GetTypeDefinition(typeHandle);
                var typeName = names.Type(typeHandle);
                var logical = MetadataOwners.LogicalDeclaredType(reader, names, typeHandle, stateMachines);
                var isGen = logical is null || logical != typeName;

                var parents = new List<string>();
                if (!typeDef.BaseType.IsNil)
                    parents.Add(names.Type(typeDef.BaseType));
                foreach (var ifaceHandle in typeDef.GetInterfaceImplementations())
                    parents.Add(names.Type(reader.GetInterfaceImplementation(ifaceHandle).Interface));
                typeParents[(names.AssemblyName, typeName)] = parents;

                foreach (var methodHandle in typeDef.GetMethods())
                {
                    var methodDef = reader.GetMethodDefinition(methodHandle);
                    var methodName = reader.GetString(methodDef.Name);
                    var sig = methodDef.DecodeSignature(names, null);
                    var paramSig = string.Join(",", sig.ParameterTypes);
                    var id = new MethodId(names.AssemblyName, typeName, methodName, paramSig);
                    handleToMethodId[methodHandle] = id;

                    if (methodName == "MoveNext" && stateMachines.ContainsKey(typeName))
                        continue;

                    var attrs = new List<string>();
                    var hasAsyncStateMachine = false;
                    foreach (var attrHandle in methodDef.GetCustomAttributes())
                    {
                        var attrType = names.Method(reader.GetCustomAttribute(attrHandle).Constructor).Type;
                        attrs.Add(attrType);
                        if (attrType == "System.Runtime.CompilerServices.AsyncStateMachineAttribute")
                            hasAsyncStateMachine = true;
                    }

                    var isRuntimeAsync = ((int)methodDef.ImplAttributes & RuntimeAsyncImplFlag) != 0;
                    var isAsyncVoid = sig.ReturnType == "Void" && (hasAsyncStateMachine || isRuntimeAsync);
                    _ = collector.CollectFromMethodSignature(methodDef);
                    var hasPointerSig = collector.SawPointerType;
                    var tokenText = "0x" + MetadataTokens.GetToken(methodHandle).ToString("x8", CultureInfo.InvariantCulture);

                    var node = new CallGraphMethod(id, tokenText, methodDef.Attributes, methodDef.ImplAttributes,
                        sig.ReturnType, isGen, isAsyncVoid, hasPointerSig, attrs);
                    methods[id] = node;

                    if (entryPointToken != 0 && MetadataTokens.GetToken(methodHandle) == entryPointToken)
                        entryPoints.Add(id);
                }
            }

            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var typeDef = reader.GetTypeDefinition(typeHandle);
                var typeName = names.Type(typeHandle);

                foreach (var methodHandle in typeDef.GetMethods())
                {
                    var methodDef = reader.GetMethodDefinition(methodHandle);
                    if (methodDef.RelativeVirtualAddress == 0) continue;
                    totalBodies++;

                    var methodName = reader.GetString(methodDef.Name);
                    StateMachineOwner? smOwner = null;
                    var isStateMachineBody = methodName == "MoveNext" && stateMachines.TryGetValue(typeName, out smOwner);
                    var ownerId = isStateMachineBody ? handleToMethodId[smOwner!.Handle] : handleToMethodId[methodHandle];

                    if (!methods.TryGetValue(ownerId, out var ownerNode)) continue;

                    var body = pe.GetMethodBody(methodDef.RelativeVirtualAddress);
                    _ = collector.CollectFromLocalSignature(body.LocalSignature);
                    var hasPointerLocals = collector.SawPointerType;
                    var instructions = IlReader.Read(body.GetILContent().AsSpan());
                    var callerLocation = typeName + "." + methodName;
                    var callerToken = "0x" + MetadataTokens.GetToken(methodHandle).ToString("x8", CultureInfo.InvariantCulture);
                    ownerNode.Bodies.Add(new(methodHandle, callerLocation, callerToken, isStateMachineBody, hasPointerLocals, instructions));

                    List<string>? strings = captureUserStrings ? [] : null;
                    foreach (var ins in instructions)
                    {
                        if (captureUserStrings && ins.Kind == IlOperandKind.String)
                        {
                            var strHandle = MetadataTokens.UserStringHandle(ins.Token);
                            if (!strHandle.IsNil)
                                strings!.Add(reader.GetUserString(strHandle));
                        }
                        if (ins.Kind != IlOperandKind.Method) continue;
                        var targetHandle = MetadataTokens.EntityHandle(ins.Token);
                        if (TryResolveMethodId(reader, names, targetHandle, out var calleeId))
                        {
                            // Fold MoveNext calls to a state machine back onto the state machine's owning method.
                            if (calleeId.Name == "MoveNext" && calleeId.Assembly == names.AssemblyName
                                && stateMachines.TryGetValue(calleeId.Type, out var targetOwner))
                            {
                                calleeId = handleToMethodId[targetOwner.Handle];
                            }
                            if (calleeId != ownerId)
                                pendingEdges.Add((ownerId, calleeId));
                        }
                    }

                    if (captureUserStrings && strings is { Count: > 0 })
                    {
                        userStrings[ownerId] = userStrings.TryGetValue(ownerId, out var existing)
                            ? [.. existing, .. strings]
                            : strings;
                    }
                }
            }
        }

        foreach (var (caller, callee) in pendingEdges)
        {
            if (methods.TryGetValue(caller, out var callerNode) && methods.TryGetValue(callee, out var calleeNode))
            {
                callerNode.Callees.Add(callee);
                calleeNode.Callers.Add(caller);
            }
        }

        return new(sourcePaths, assemblies, totalBodies, methods, typeParents, entryPoints, userStrings);
    }

    public static bool TryResolveMethodId(MetadataReader reader, MetadataNames names, EntityHandle handle, [NotNullWhen(true)] out MethodId? id)
    {
        if (handle.Kind == HandleKind.MethodSpecification)
            handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;

        if (handle.Kind == HandleKind.MethodDefinition)
        {
            var def = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
            var sig = def.DecodeSignature(names, null);
            id = new(names.AssemblyName, names.Type(def.GetDeclaringType()), reader.GetString(def.Name),
                string.Join(",", sig.ParameterTypes));
            return true;
        }
        if (handle.Kind == HandleKind.MemberReference)
        {
            var member = reader.GetMemberReference((MemberReferenceHandle)handle);
            if (member.GetKind() != MemberReferenceKind.Method)
            {
                id = null;
                return false;
            }
            var sig = member.DecodeMethodSignature(names, null);
            id = new(names.Scope(member.Parent), names.Type(member.Parent), reader.GetString(member.Name),
                string.Join(",", sig.ParameterTypes));
            return true;
        }
        id = null;
        return false;
    }
}
