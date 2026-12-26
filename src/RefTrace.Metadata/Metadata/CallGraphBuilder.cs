using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Collections.Immutable;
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
            var sigNames = new CallGraphSignatureProvider(names);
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
                    var sig = methodDef.DecodeSignature(sigNames, null);
                    var paramSig = FormatParameters(sig);
                    var id = new MethodId(names.AssemblyName, typeName, methodName, paramSig);
                    handleToMethodId[methodHandle] = id;

                    if (methodName == "MoveNext" && stateMachines.ContainsKey(typeName))
                        continue;

                    var attrs = methodDef.GetCustomAttributes()
                        .Select(a => names.Method(reader.GetCustomAttribute(a).Constructor).Type).ToList();
                    var tokenText = "0x" + MetadataTokens.GetToken(methodHandle).ToString("x8", CultureInfo.InvariantCulture);

                    methods[id] = new(id, tokenText, methodDef.Attributes, isGen, attrs);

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
                    var instructions = IlReader.Read(body.GetILContent().AsSpan());
                    ownerNode.HasBody = true;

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
            if (methods.TryGetValue(caller, out var callerNode) && methods.ContainsKey(callee))
                callerNode.Callees.Add(callee);
        }

        return new(sourcePaths, assemblies, totalBodies, methods, typeParents, entryPoints, userStrings);
    }

    public static bool TryResolveMethodId(MetadataReader reader, MetadataNames names, EntityHandle handle, [NotNullWhen(true)] out MethodId? id)
    {
        var sigNames = new CallGraphSignatureProvider(names);
        if (handle.Kind == HandleKind.MethodSpecification)
            handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;

        if (handle.Kind == HandleKind.MethodDefinition)
        {
            var def = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
            var sig = def.DecodeSignature(sigNames, null);
            id = new(names.AssemblyName, names.Type(def.GetDeclaringType()), reader.GetString(def.Name),
                FormatParameters(sig));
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
                FormatParameters(sig));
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

    private sealed class CallGraphSignatureProvider(MetadataNames names) : ISignatureTypeProvider<string, object?>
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
}
