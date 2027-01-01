using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace RefTrace.Metadata;

internal sealed record MethodId(
    string Assembly,
    string Type,
    string Name,
    string ParameterSignature,
    string ReturnType)
{
    public string DisplayName => Type + "." + Name;

    public string FullDisplayName => Name is "op_Implicit" or "op_Explicit"
        ? (ParameterSignature.Length == 0 ? $"{Type}.{Name}() -> {ReturnType}" : $"{Type}.{Name}({ParameterSignature}) -> {ReturnType}")
        : (ParameterSignature.Length == 0 ? $"{Type}.{Name}()" : $"{Type}.{Name}({ParameterSignature})");
}

internal sealed class CallGraphMethod(
    MethodId id,
    string token,
    MethodAttributes attributes,
    bool isCompilerGenerated,
    IReadOnlyList<string> customAttributes)
{
    public MethodId Id { get; } = id;
    public string Token { get; } = token;
    public MethodAttributes Attributes { get; } = attributes;
    public bool IsCompilerGenerated { get; } = isCompilerGenerated;
    public IReadOnlyList<string> CustomAttributes { get; } = customAttributes;
    public bool HasBody { get; set; }
    public HashSet<MethodId> Callees { get; } = [];
}

internal sealed class StaticCallGraph(
    IReadOnlyList<string> sourcePaths,
    IReadOnlyList<string> assemblies,
    int methodBodiesScanned,
    Dictionary<MethodId, CallGraphMethod> methods,
    HashSet<MethodId> entryPoints)
{
    public IReadOnlyList<string> SourcePaths { get; } = sourcePaths;
    public IReadOnlyList<string> Assemblies { get; } = assemblies;
    public int MethodBodiesScanned { get; } = methodBodiesScanned;
    public Dictionary<MethodId, CallGraphMethod> Methods { get; } = methods;
    public HashSet<MethodId> EntryPoints { get; } = entryPoints;
}

internal sealed class CallGraphBuilder
{
    private readonly List<string> _sourcePaths = [];
    private readonly List<string> _assemblies = [];
    private readonly Dictionary<MethodId, CallGraphMethod> _methods = [];
    private readonly HashSet<MethodId> _entryPoints = [];
    private readonly List<(MethodId Caller, MethodId Callee)> _pendingEdges = [];
    private int _totalBodies;

    internal sealed class SignatureProvider(MetadataNames names) : ISignatureTypeProvider<string, object?>
    {
        public string GetTypeFromDefinition(MetadataReader metadata, TypeDefinitionHandle handle, byte rawTypeKind)
            => names.GetTypeFromDefinition(metadata, handle, rawTypeKind);
        public string GetTypeFromReference(MetadataReader metadata, TypeReferenceHandle handle, byte rawTypeKind)
            => names.GetTypeFromReference(metadata, handle, rawTypeKind);
        public string GetTypeFromSpecification(MetadataReader metadata, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
            => metadata.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        public string GetArrayType(string elementType, ArrayShape shape)
            => shape.Rank <= 1 ? elementType + "[]" : elementType + "[" + new string(',', shape.Rank - 1) + "]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "method-pointer";
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments)
            => $"{genericType}<{string.Join(",", typeArguments)}>";
        public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;
        public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetPinnedType(string elementType) => elementType;
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSZArrayType(string elementType) => elementType + "[]";
    }

    public Dictionary<MethodDefinitionHandle, MethodId> RegisterAssembly(
        string sourcePath,
        PEReader pe,
        MetadataReader reader,
        MetadataNames names,
        SignatureProvider sigNames,
        IReadOnlyDictionary<string, StateMachineOwner> stateMachines)
    {
        _sourcePaths.Add(sourcePath);
        _assemblies.Add(names.AssemblyName);

        var entryPointToken = pe.PEHeaders.CorHeader is { } corHeader && (corHeader.Flags & CorFlags.NativeEntryPoint) == 0
            ? corHeader.EntryPointTokenOrRelativeVirtualAddress
            : 0;

        var handleToMethodId = new Dictionary<MethodDefinitionHandle, MethodId>();

        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var typeDef = reader.GetTypeDefinition(typeHandle);
            var typeName = names.Type(typeHandle);
            var logical = MetadataOwners.LogicalDeclaredType(reader, names, typeHandle, stateMachines);
            var isGen = logical is null || logical != typeName;

            foreach (var methodHandle in typeDef.GetMethods())
            {
                var methodDef = reader.GetMethodDefinition(methodHandle);
                var methodName = reader.GetString(methodDef.Name);
                var sig = methodDef.DecodeSignature(sigNames, null);
                var paramSig = FormatParameters(sig);
                var id = new MethodId(names.AssemblyName, typeName, methodName, paramSig, sig.ReturnType);
                handleToMethodId[methodHandle] = id;

                if (methodName == "MoveNext" && stateMachines.ContainsKey(typeName))
                    continue;

                var attrs = methodDef.GetCustomAttributes()
                    .Select(a => names.Method(reader.GetCustomAttribute(a).Constructor).Type).ToList();
                var tokenText = "0x" + MetadataTokens.GetToken(methodHandle).ToString("x8", CultureInfo.InvariantCulture);

                _methods[id] = new(id, tokenText, methodDef.Attributes, isGen, attrs);

                if (entryPointToken != 0 && MetadataTokens.GetToken(methodHandle) == entryPointToken)
                    _entryPoints.Add(id);
            }
        }

        return handleToMethodId;
    }

    public void RecordMethodBody(
        MetadataReader reader,
        MetadataNames names,
        SignatureProvider sigNames,
        IReadOnlyDictionary<string, StateMachineOwner> stateMachines,
        IReadOnlyDictionary<MethodDefinitionHandle, MethodId> handleToMethodId,
        string typeName,
        MethodDefinitionHandle methodHandle,
        string methodName,
        IReadOnlyList<IlOperation> operations)
    {
        _totalBodies++;

        StateMachineOwner? smOwner = null;
        var isStateMachineBody = methodName == "MoveNext" && stateMachines.TryGetValue(typeName, out smOwner);
        var ownerId = isStateMachineBody ? handleToMethodId[smOwner!.Handle] : handleToMethodId[methodHandle];

        if (!_methods.TryGetValue(ownerId, out var ownerNode)) return;
        ownerNode.HasBody = true;

        for (var i = 0; i < operations.Count; i++)
        {
            var op = operations[i];
            if (op.Code is ILOpCode.Ldsfld or ILOpCode.Ldsflda or ILOpCode.Stsfld)
            {
                // Before the first use of a static field the static constructor of its type runs.
                var field = names.Field(MetadataTokens.EntityHandle(op.Operand));
                _pendingEdges.Add((ownerId, new(field.Assembly, field.Type, ".cctor", "", nameof(PrimitiveTypeCode.Void))));
                continue;
            }
            if (op.Code is not (ILOpCode.Jmp or ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Newobj or ILOpCode.Ldftn or ILOpCode.Ldvirtftn))
                continue;
            var targetHandle = MetadataTokens.EntityHandle(op.Operand);
            if (TryResolveMethodId(reader, names, sigNames, targetHandle, out var calleeId))
            {
                // Fold MoveNext calls to a state machine back onto the state machine's owning method.
                if (calleeId.Name == "MoveNext" && calleeId.Assembly == names.AssemblyName
                    && stateMachines.TryGetValue(calleeId.Type, out var targetOwner))
                {
                    calleeId = handleToMethodId[targetOwner.Handle];
                }
                if (calleeId != ownerId)
                    _pendingEdges.Add((ownerId, calleeId));
            }
        }
    }

    public StaticCallGraph Build()
    {
        foreach (var (caller, callee) in _pendingEdges)
        {
            if (_methods.TryGetValue(caller, out var callerNode) && _methods.ContainsKey(callee))
                callerNode.Callees.Add(callee);
        }

        return new(_sourcePaths, _assemblies, _totalBodies, _methods, _entryPoints);
    }

    public static bool TryResolveMethodId(
        MetadataReader reader,
        MetadataNames names,
        SignatureProvider sigNames,
        EntityHandle handle,
        [NotNullWhen(true)] out MethodId? id)
    {
        if (handle.Kind == HandleKind.MethodSpecification)
            handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;

        if (handle.Kind == HandleKind.MethodDefinition)
        {
            var def = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
            var sig = def.DecodeSignature(sigNames, null);
            id = new(names.AssemblyName, names.Type(def.GetDeclaringType()), reader.GetString(def.Name),
                FormatParameters(sig), sig.ReturnType);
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
            var sig = member.DecodeMethodSignature(sigNames, null);
            id = new(names.Scope(member.Parent), names.Type(member.Parent), reader.GetString(member.Name),
                FormatParameters(sig), sig.ReturnType);
            return true;
        }
        id = null;
        return false;
    }

    private static string FormatParameters(MethodSignature<string> sig)
    {
        var args = string.Join(",", sig.ParameterTypes);
        return sig.GenericParameterCount > 0 ? $"<{sig.GenericParameterCount}>:{args}" : args;
    }
}
