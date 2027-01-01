using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using RefTrace.Core;

namespace RefTrace.Metadata;

internal sealed class EffectAssembly(PEReader pe, MetadataReader reader, MetadataNames names, string sourcePath)
{
    public PEReader Pe { get; } = pe;
    public MetadataReader Reader { get; } = reader;
    public MetadataNames Names { get; } = names;
    public string Name => Names.AssemblyName;
    public string SourcePath { get; } = sourcePath;
    public bool IsDebugBuild { get; } = HasDisableOptimizations(reader, names);
    public EffectTypeProvider Types { get; } = new(names);
    public Dictionary<string, StateMachineOwner> StateMachines { get; } = MetadataOwners.StateMachineOwners(reader, names);
    public List<EffectTypeDefinition> TypeDefinitions { get; } = [];
    public Dictionary<MethodDefinitionHandle, EffectMethod> Methods { get; } = [];
    public Dictionary<int, EffectMethodReference> MethodReferences { get; } = [];
    public Dictionary<int, EffectFieldReference> FieldReferences { get; } = [];
    private readonly Dictionary<int, EffectType> _types = [];

    private static bool HasDisableOptimizations(MetadataReader reader, MetadataNames names)
    {
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (!string.Equals(names.Method(attribute.Constructor).Type, "System.Diagnostics.DebuggableAttribute", StringComparison.Ordinal))
                continue;
            var value = reader.GetBlobReader(attribute.Value);
            if (value.RemainingBytes < 4 || value.ReadUInt16() != 1) continue;
            var paramCount = CtorParameterCount(reader, attribute.Constructor);
            if (paramCount == 1 && value.RemainingBytes >= 4)
                return (value.ReadInt32() & (int)System.Diagnostics.DebuggableAttribute.DebuggingModes.DisableOptimizations) != 0;
            if (paramCount == 2 && value.RemainingBytes >= 2)
            {
                _ = value.ReadByte();
                return value.ReadByte() != 0;
            }
        }
        return false;
    }

    private static int CtorParameterCount(MetadataReader reader, EntityHandle constructor)
    {
        var signature = constructor.Kind switch
        {
            HandleKind.MemberReference => reader.GetBlobReader(reader.GetMemberReference((MemberReferenceHandle)constructor).Signature),
            HandleKind.MethodDefinition => reader.GetBlobReader(reader.GetMethodDefinition((MethodDefinitionHandle)constructor).Signature),
            _ => default
        };
        if (signature.RemainingBytes < 2) return -1;
        _ = signature.ReadSignatureHeader();
        return signature.ReadCompressedInteger();
    }

    public EffectType TypeOf(EntityHandle handle)
    {
        var token = MetadataTokens.GetToken(handle);
        if (_types.TryGetValue(token, out var known)) return known;
        return _types[token] = handle.Kind switch
        {
            HandleKind.TypeDefinition => Types.GetTypeFromDefinition(Reader, (TypeDefinitionHandle)handle, 0),
            HandleKind.TypeReference => Types.GetTypeFromReference(Reader, (TypeReferenceHandle)handle, 0),
            HandleKind.TypeSpecification => Types.GetTypeFromSpecification(Reader, null, (TypeSpecificationHandle)handle, 0),
            _ => new(EffectTypeKind.Named, Names.Type(handle), Name)
        };
    }
}

internal sealed class EffectTypeDefinition(EffectAssembly assembly, TypeDefinitionHandle handle, string name, TypeAttributes attributes, bool isValueType,
    bool isGenerated, EffectType? baseType, ImmutableArray<EffectType> interfaces)
{
    public EffectAssembly Assembly { get; } = assembly;
    public TypeDefinitionHandle Handle { get; } = handle;
    public string Name { get; } = name;
    public TypeAttributes Attributes { get; } = attributes;
    public bool IsValueType { get; } = isValueType;
    // Written by the compiler: a closure, a state machine, a cache of delegates or a helper of its own.
    public bool IsGenerated { get; } = isGenerated;
    public bool IsCompilerHelper { get; } = name.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal) || IsCoverage(name);
    public EffectType? BaseType { get; } = baseType;
    public ImmutableArray<EffectType> Interfaces { get; } = interfaces;
    public bool IsInterface => Attributes.HasFlag(TypeAttributes.Interface);
    public bool IsSealed => Attributes.HasFlag(TypeAttributes.Sealed) || IsValueType;
    public bool IsDelegate => BaseType?.Name == "System.MulticastDelegate";
    // Written by the System.Text.Json source generator: it caches what it looks up about a type, and that is no
    // state of the program either.
    public bool IsSerializerContext { get; } = baseType?.Name == "System.Text.Json.Serialization.JsonSerializerContext";

    // `dotnet test --coverage` rewrites a DLL on Linux and macOS: each block counts itself in a type it adds.
    public static bool IsCoverage(string typeName) => typeName.StartsWith("Microsoft.CodeCoverage.Instrumentation.", StringComparison.Ordinal);

    public List<EffectMethod> Methods { get; } = [];
    public Dictionary<string, EffectMethod> MethodsByKey { get; } = new(StringComparer.Ordinal);
    public List<(EffectMethodReference Declaration, EffectMethod Body)> ExplicitImplementations { get; } = [];
    // Asked for with every value that is read from an object, so worked out once.
    public HashSet<string>? SupertypeNames { get; set; }
    public bool? HasUnknownBase { get; set; }
}

internal sealed class MethodCfg
{
    public required IReadOnlyList<IlOperation> Operations { get; init; }
    public required ImmutableArray<EffectType> VariableTypes { get; init; }
    public required bool HasPointerLocal { get; init; }
    public required Dictionary<int, int> IndexOf { get; init; }
    public required List<int>?[] HandlersAt { get; init; }
    public required Dictionary<int, EffectType?> Caught { get; init; }
    public required bool[] IsJumpTarget { get; init; }
    public required bool HasExceptionRegions { get; init; }

    public int IndexAt(EffectMethod method, int offset)
        => IndexOf.TryGetValue(offset, out var index)
            ? index
            : throw new BadImageFormatException($"{method.DisplayName} jumps into the middle of an instruction at {MethodFacts.At(offset)}.");

    public static MethodCfg Build(EffectMethod method)
    {
        var assembly = method.Assembly;
        var operations = method.Operations;
        var body = method.Body;
        var locals = body.LocalSignature.IsNil
            ? ImmutableArray<EffectType>.Empty
            : assembly.Reader.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(assembly.Types, null);
        var hasPointerLocal = false;
        for (var i = 0; i < locals.Length; i++)
        {
            if (locals[i].HasPointer())
            {
                hasPointerLocal = true;
                break;
            }
        }

        var argCount = method.ArgumentCount;
        var varBuilder = ImmutableArray.CreateBuilder<EffectType>(argCount + locals.Length);
        for (var i = 0; i < argCount; i++)
        {
            var argType = method.ArgumentType(i);
            varBuilder.Add(i == 0 && method.HasThis && method.Type.IsValueType ? EffectType.ReferenceTo(argType) : argType);
        }
        varBuilder.AddRange(locals);

        var indexOf = new Dictionary<int, int>(operations.Count);
        for (var i = 0; i < operations.Count; i++) indexOf[operations[i].Offset] = i;

        int IndexAtOffset(int offset)
            => indexOf.TryGetValue(offset, out var idx)
                ? idx
                : throw new BadImageFormatException($"{method.DisplayName} jumps into the middle of an instruction at {MethodFacts.At(offset)}.");

        var handlersAt = new List<int>?[operations.Count];
        var caught = new Dictionary<int, EffectType?>();
        var hasRegions = body.ExceptionRegions.Length > 0;
        foreach (var region in body.ExceptionRegions)
        {
            var handlers = new List<int>(region.Kind == ExceptionRegionKind.Filter ? 2 : 1) { IndexAtOffset(region.HandlerOffset) };
            caught[handlers[0]] = region.Kind == ExceptionRegionKind.Catch && !region.CatchType.IsNil ? assembly.TypeOf(region.CatchType) : null;
            if (region.Kind == ExceptionRegionKind.Filter)
            {
                handlers.Add(IndexAtOffset(region.FilterOffset));
                caught[handlers[1]] = null;
            }
            for (var i = IndexAtOffset(region.TryOffset); i < operations.Count && operations[i].Offset < region.TryOffset + region.TryLength; i++)
                (handlersAt[i] ??= []).AddRange(handlers);
        }

        var isJumpTarget = new bool[operations.Count];
        foreach (var operation in operations)
        {
            if (operation.Targets is { } many)
                foreach (var target in many) isJumpTarget[IndexAtOffset(target)] = true;
            else if (operation.Code is >= ILOpCode.Br_s and <= ILOpCode.Blt_un or ILOpCode.Leave or ILOpCode.Leave_s)
                isJumpTarget[IndexAtOffset(operation.Operand)] = true;
        }
        for (var i = 1; i < handlersAt.Length; i++)
            if (!ReferenceEquals(handlersAt[i], handlersAt[i - 1]) && handlersAt[i]?.Count != handlersAt[i - 1]?.Count)
                isJumpTarget[i] = true;

        return new()
        {
            Operations = operations,
            VariableTypes = varBuilder.MoveToImmutable(),
            HasPointerLocal = hasPointerLocal,
            IndexOf = indexOf,
            HandlersAt = handlersAt,
            Caught = caught,
            IsJumpTarget = isJumpTarget,
            HasExceptionRegions = hasRegions
        };
    }
}

internal sealed partial class EffectMethod(int index, EffectTypeDefinition type, MethodDefinitionHandle handle, string name, MethodDefinition definition,
    MethodSignature<EffectType> signature, IReadOnlySet<string> attributes, bool hasPointerSignature, ImmutableArray<string?> parameterNames,
    IReadOnlySet<int> outParameters)
{
    private const int RuntimeAsyncFlag = 0x2000;

    public int Index { get; } = index;
    public EffectTypeDefinition Type { get; } = type;
    public EffectAssembly Assembly => Type.Assembly;
    public MethodDefinitionHandle Handle { get; } = handle;
    public string Name { get; } = name;
    public string Token { get; } = "0x" + MetadataTokens.GetToken(handle).ToString("x8", CultureInfo.InvariantCulture);
    public MethodAttributes Attributes { get; } = definition.Attributes;
    public int BodyAddress { get; } = definition.RelativeVirtualAddress;
    public ImmutableArray<EffectType> Parameters { get; } = signature.ParameterTypes;
    public EffectType Return { get; } = signature.ReturnType;
    public int GenericArity { get; } = signature.GenericParameterCount;
    public bool HasThis { get; } = signature.Header.IsInstance;
    public bool HasPointerSignature { get; } = hasPointerSignature;
    public IReadOnlySet<int> OutParameters { get; } = outParameters;
    public string Key { get; } = EffectProgram.MethodKey(name, signature);

    public string DisplayName => Type.Name + "." + Name;
    public string Signature => field ??= $"{Type.Name}.{Name}({string.Join(",", Parameters.Select(static p => p.ReportName))})";
    // Tells overloads apart that Signature spells alike, because it leaves out generic arguments.
    public string Identity => Type.Assembly.Name + "|" + Type.Name + "|" + Key;

    // The name of a file-local type holds a hash of its file's path, which differs between two checkouts of one source.
    public static string WithoutFileHash(string identity) => FileHash().Replace(identity, "");

    [GeneratedRegex("(?<=<[^<>|]*>F)[0-9A-Fa-f]{16,}(?=__)")]
    private static partial Regex FileHash();

    public bool HasBody { get; } = definition.RelativeVirtualAddress != 0
        && (definition.ImplAttributes & MethodImplAttributes.CodeTypeMask) == MethodImplAttributes.IL;
    public bool IsPInvoke => Attributes.HasFlag(MethodAttributes.PinvokeImpl);
    public bool IsVirtual => Attributes.HasFlag(MethodAttributes.Virtual);
    public bool IsFinal => Attributes.HasFlag(MethodAttributes.Final);
    public bool IsConstructor => Name == ".ctor";
    public bool IsStaticConstructor => Name == ".cctor";
    public bool IsInitAccessor => Return.IsInitOnlyReturn;
    public bool IsRuntimeAsync { get; } = ((int)definition.ImplAttributes & RuntimeAsyncFlag) != 0;
    public bool IsAsyncVoid => Return.IsVoid && (IsRuntimeAsync || attributes.Contains("System.Runtime.CompilerServices.AsyncStateMachineAttribute"));
    public bool IsCompilerGenerated { get; } = attributes.Contains("System.Runtime.CompilerServices.CompilerGeneratedAttribute");
    // A lambda or a local function: part of the method it is written in.
    public bool IsNestedFunction { get; } = name.StartsWith('<') && (name.Contains(">b__", StringComparison.Ordinal) || name.Contains(">g__", StringComparison.Ordinal));

    // The generated MoveNext that holds this method's body, and the other way round.
    public EffectMethod? StateMachineBody { get; set; }
    public EffectMethod? StateMachineOwner { get; set; }

    public int ArgumentCount => Parameters.Length + (HasThis ? 1 : 0);

    public string ArgumentName(int argument)
    {
        if (HasThis && argument == 0) return "this";
        var parameter = argument - (HasThis ? 1 : 0);
        return parameter < parameterNames.Length && parameterNames[parameter] is { Length: > 0 } known ? known : "#" + parameter.ToString(CultureInfo.InvariantCulture);
    }

    public EffectType ArgumentType(int argument)
    {
        if (!HasThis) return Parameters[argument];
        return argument > 0 ? Parameters[argument - 1] : new(EffectTypeKind.Named, Type.Name, Type.Assembly.Name, Type.IsValueType);
    }

    public bool IsOut(int argument) => OutParameters.Contains(argument - (HasThis ? 1 : 0));

    public IReadOnlyList<IlOperation> Operations => field ??= IlReader.Decode(Body.GetILContent().AsSpan());
    public MethodBodyBlock Body => field ??= Assembly.Pe.GetMethodBody(BodyAddress);
    public MethodCfg Cfg => field ??= MethodCfg.Build(this);
}

// A method as a call names it: the declaring type with its arguments, the signature in the definition's terms.
internal sealed class EffectMethodReference(string assembly, EffectType declaringType, string name, MethodSignature<EffectType> signature,
    ImmutableArray<EffectType> methodArguments, EffectMethod? definition)
{
    private Dictionary<string, ExternalCall>? _constrainedKnown;

    public string Assembly { get; } = assembly;
    public EffectType DeclaringType { get; } = declaringType;
    public string Name { get; } = name;
    public bool HasThis { get; } = signature.Header.IsInstance;
    public int GenericArity { get; } = signature.GenericParameterCount;
    public ImmutableArray<EffectType> MethodArguments { get; } = methodArguments;
    public EffectMethod? Definition { get; } = definition;
    public ImmutableArray<EffectType> DeclaredParameters { get; } = signature.ParameterTypes;
    public ImmutableArray<EffectType> Parameters { get; } = [.. signature.ParameterTypes.Select(p => p.Substitute(declaringType.Arguments, methodArguments))];
    public EffectType Return { get; } = signature.ReturnType.Substitute(declaringType.Arguments, methodArguments);
    public string DisplayName => DeclaringType.Name + "." + Name;
    public string DeclaredKey => field ??= Name
        + (GenericArity == 0 ? "" : "``" + GenericArity.ToString(CultureInfo.InvariantCulture))
        + "(" + string.Join(",", DeclaredParameters.Select(static p => p.Display)) + ")";
    // What is known of the method when it lies outside the scan, for a call on its declaring type.
    public ExternalCall Known => field ??= new(this, DeclaringType);
    public ExternalCall KnownOn(EffectType on)
    {
        if (ReferenceEquals(on, DeclaringType)) return Known;
        _constrainedKnown ??= new(StringComparer.Ordinal);
        if (_constrainedKnown.TryGetValue(on.Display, out var known)) return known;
        return _constrainedKnown[on.Display] = new(this, on);
    }
    // Reference assemblies and the ones that ship with .NET and ASP.NET Core.
    public bool IsFramework { get; } = assembly is "mscorlib" or "netstandard" or "System" or "WindowsBase"
        || assembly.StartsWith("System.", StringComparison.Ordinal) || assembly.StartsWith("Microsoft.", StringComparison.Ordinal);
}

// IsOpen: code outside the scan can write the field too. IsGenerated: the field holds a closure's variable, a state
// machine's progress or a cache, which is no state of the program.
internal sealed record EffectFieldReference(string Assembly, string DeclaringType, string Name, EffectType Type, bool IsReadOnly, bool IsOpen,
    bool IsGenerated)
{
    public string Key { get; } = DeclaringType + "." + Name;
}

// The scanned assemblies, opened together: what a token names, and which scanned methods implement a call.
internal sealed class EffectProgram : IDisposable
{
    // A call that can reach more methods than this says too little about any of them to be followed.
    public const int MaxImplementations = 32;

    private readonly List<PEReader> _readers = [];
    private readonly List<EffectAssembly> _assemblies = [];
    private readonly Dictionary<(string Assembly, string Name), EffectTypeDefinition> _types = [];
    private readonly Dictionary<string, List<(EffectTypeDefinition Type, EffectType As)>> _subtypes = new(StringComparer.Ordinal);
    private readonly Dictionary<EffectTypeDefinition, IReadOnlyList<EffectType>> _supertypes = [];
    private readonly Dictionary<(string Assembly, string Declaring, string Key, string? ReceiverAssembly, string? Receiver), IReadOnlyList<EffectMethod>> _implementations = [];

    public IReadOnlyList<EffectAssembly> Assemblies => _assemblies;
    public List<EffectMethod> Methods { get; } = [];

    public EffectProgram(IReadOnlyList<(Stream Stream, string SourcePath)> inputs)
    {
        try
        {
            foreach (var (stream, path) in inputs) Load(stream, path);
            foreach (var assembly in _assemblies) LoadTypes(assembly);
            foreach (var assembly in _assemblies) LinkStateMachines(assembly);
            foreach (var assembly in _assemblies) LoadExplicitImplementations(assembly);
            foreach (var type in _types.Values)
                foreach (var super in Supertypes(type))
                {
                    if (!_subtypes.TryGetValue(super.Name, out var list)) _subtypes[super.Name] = list = [];
                    list.Add((type, super));
                }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var reader in _readers) reader.Dispose();
    }

    private void Load(Stream stream, string path)
    {
        if (stream.CanSeek) stream.Position = 0;
        // Read as a whole, because --since reads an assembly without an old build a second time from the same stream.
        var pe = new PEReader(stream, PEStreamOptions.LeaveOpen | PEStreamOptions.PrefetchEntireImage);
        _readers.Add(pe);
        var (reader, names) = PeMetadata.OpenMetadata(
            pe,
            $"IL analysis requires a managed PE with metadata: {path}",
            $"Expected an assembly manifest: {path}");
        if (_assemblies.Find(a => string.Equals(a.Name, names.AssemblyName, StringComparison.Ordinal)) is { } twin)
            throw new InspectionException("invalid-argument", $"Two inputs are the same assembly {names.AssemblyName}: {twin.SourcePath} and {path}.");
        _assemblies.Add(new(pe, reader, names, path));
    }

    internal static string MethodKey(string name, MethodSignature<EffectType> signature)
        => name + (signature.GenericParameterCount == 0 ? "" : "``" + signature.GenericParameterCount.ToString(CultureInfo.InvariantCulture))
           + "(" + string.Join(",", signature.ParameterTypes.Select(static p => p.Display)) + ")" + signature.ReturnType.Display;

    private void LoadTypes(EffectAssembly assembly)
    {
        var reader = assembly.Reader;
        var stateMachines = assembly.StateMachines;
        var isGeneratedCache = new Dictionary<TypeDefinitionHandle, bool>();
        foreach (var handle in reader.TypeDefinitions)
        {
            var definition = reader.GetTypeDefinition(handle);
            var name = assembly.Names.Type(handle);
            var baseType = definition.BaseType.IsNil ? null : assembly.TypeOf(definition.BaseType);
            var type = new EffectTypeDefinition(assembly, handle, name, definition.Attributes, baseType?.Name is "System.ValueType" or "System.Enum",
                IsGenerated(reader, assembly.Names, handle, stateMachines, isGeneratedCache) || EffectTypeDefinition.IsCoverage(name), baseType,
                [.. definition.GetInterfaceImplementations().Select(i => assembly.TypeOf(reader.GetInterfaceImplementation(i).Interface))]);
            _types[(assembly.Name, name)] = type;
            assembly.TypeDefinitions.Add(type);
            foreach (var methodHandle in definition.GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                var methodName = reader.GetString(method.Name);
                var signature = method.DecodeSignature(assembly.Types, null);
                var attributes = method.GetCustomAttributes()
                    .Select(a => assembly.Names.Method(reader.GetCustomAttribute(a).Constructor).Type).ToHashSet(StringComparer.Ordinal);
                var hasPointerSignature = signature.ReturnType.HasPointer() || signature.ParameterTypes.Any(static p => p.HasPointer());
                var parameterNames = new string?[signature.ParameterTypes.Length];
                var outParameters = new HashSet<int>();
                foreach (var parameterHandle in method.GetParameters())
                {
                    var parameter = reader.GetParameter(parameterHandle);
                    if (parameter.SequenceNumber < 1 || parameter.SequenceNumber > parameterNames.Length) continue;
                    var paramIndex = parameter.SequenceNumber - 1;
                    parameterNames[paramIndex] = reader.GetString(parameter.Name);
                    if (parameter.Attributes.HasFlag(ParameterAttributes.Out) && !parameter.Attributes.HasFlag(ParameterAttributes.In)
                        && signature.ParameterTypes[paramIndex].Kind == EffectTypeKind.ByReference)
                        outParameters.Add(paramIndex);
                }
                var item = new EffectMethod(Methods.Count, type, methodHandle, methodName, method, signature,
                    attributes, hasPointerSignature, [.. parameterNames], outParameters);
                Methods.Add(item);
                type.Methods.Add(item);
                type.MethodsByKey[item.Key] = item;
                assembly.Methods[methodHandle] = item;
            }
        }
    }

    // Written by the compiler, or nested in something that is.
    private static bool IsGenerated(
        MetadataReader reader,
        MetadataNames names,
        TypeDefinitionHandle handle,
        Dictionary<string, StateMachineOwner> stateMachines,
        Dictionary<TypeDefinitionHandle, bool> cache)
    {
        if (cache.TryGetValue(handle, out var cached)) return cached;
        var declaring = reader.GetTypeDefinition(handle).GetDeclaringType();
        var generated = stateMachines.ContainsKey(names.Type(handle))
            || MetadataOwners.IsCompilerGenerated(reader, names, handle)
            || (!declaring.IsNil && IsGenerated(reader, names, declaring, stateMachines, cache));
        return cache[handle] = generated;
    }

    private void LinkStateMachines(EffectAssembly assembly)
    {
        foreach (var (stateMachine, owner) in assembly.StateMachines)
        {
            if (FindType(assembly.Name, stateMachine)?.Methods.Find(m => m.Name == "MoveNext") is not { } body) continue;
            body.StateMachineOwner = assembly.Methods[owner.Handle];
            body.StateMachineOwner.StateMachineBody = body;
        }
    }

    private void LoadExplicitImplementations(EffectAssembly assembly)
    {
        foreach (var type in assembly.TypeDefinitions)
        {
            foreach (var implementationHandle in assembly.Reader.GetTypeDefinition(type.Handle).GetMethodImplementations())
            {
                var implementation = assembly.Reader.GetMethodImplementation(implementationHandle);
                if (MethodOf(assembly, implementation.MethodBody).Definition is { } body)
                    type.ExplicitImplementations.Add((MethodOf(assembly, implementation.MethodDeclaration), body));
            }
        }
    }

    public EffectTypeDefinition? FindType(string assembly, string name) => _types.GetValueOrDefault((assembly, name));
    // The type, or the one a closure or a state machine was written in.
    public EffectTypeDefinition WrittenIn(EffectTypeDefinition type)
        => type.Name.IndexOf("+<", StringComparison.Ordinal) is > 0 and var end && FindType(type.Assembly.Name, type.Name[..end]) is { } outer ? outer : type;

    public EffectTypeDefinition? FindType(EffectType? type) => type is { Kind: EffectTypeKind.Named } ? FindType(type.Assembly, type.Name) : null;

    public EffectMethodReference MethodOf(EffectAssembly assembly, EntityHandle handle)
    {
        var token = MetadataTokens.GetToken(handle);
        if (assembly.MethodReferences.TryGetValue(token, out var known)) return known;
        var arguments = ImmutableArray<EffectType>.Empty;
        if (handle.Kind == HandleKind.MethodSpecification)
        {
            var specification = assembly.Reader.GetMethodSpecification((MethodSpecificationHandle)handle);
            arguments = specification.DecodeSignature(assembly.Types, null);
            handle = specification.Method;
        }
        EffectMethodReference result;
        if (handle.Kind == HandleKind.MethodDefinition)
        {
            var definition = assembly.Reader.GetMethodDefinition((MethodDefinitionHandle)handle);
            result = new(assembly.Name, assembly.TypeOf(definition.GetDeclaringType()), assembly.Reader.GetString(definition.Name),
                definition.DecodeSignature(assembly.Types, null), arguments, assembly.Methods.GetValueOrDefault((MethodDefinitionHandle)handle));
        }
        else if (handle.Kind == HandleKind.MemberReference)
        {
            var member = assembly.Reader.GetMemberReference((MemberReferenceHandle)handle);
            var name = assembly.Reader.GetString(member.Name);
            var signature = member.DecodeMethodSignature(assembly.Types, null);
            var declaring = member.Parent.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification
                ? assembly.TypeOf(member.Parent)
                : new(EffectTypeKind.Named, member.Parent.Kind.ToString(), assembly.Name);
            result = new(assembly.Names.Scope(member.Parent), declaring, name, signature, arguments,
                FindType(declaring)?.MethodsByKey.GetValueOrDefault(MethodKey(name, signature)));
        }
        else throw new BadImageFormatException("A method instruction has an invalid metadata token.");
        return assembly.MethodReferences[token] = result;
    }

    public EffectFieldReference FieldOf(EffectAssembly assembly, EntityHandle handle)
    {
        var token = MetadataTokens.GetToken(handle);
        if (assembly.FieldReferences.TryGetValue(token, out var known)) return known;
        var (scope, typeName, name, _, _) = assembly.Names.Field(handle);
        EffectType type;
        // A reference does not say whether the field is readonly, its definition does. Without the definition the
        // field counts as readonly: what is unknown is no finding.
        FieldDefinition? definition = null;
        var owner = assembly;
        var declaringType = FindType(scope, typeName);
        if (handle.Kind == HandleKind.FieldDefinition)
        {
            definition = assembly.Reader.GetFieldDefinition((FieldDefinitionHandle)handle);
            type = definition.Value.DecodeSignature(assembly.Types, null);
        }
        else
        {
            var member = assembly.Reader.GetMemberReference((MemberReferenceHandle)handle);
            var declaring = assembly.TypeOf(member.Parent);
            type = member.DecodeFieldSignature(assembly.Types, null).Substitute(declaring.Arguments, []);
            for (var current = declaringType; current is not null && definition is null; current = FindType(current.BaseType))
            {
                owner = current.Assembly;
                foreach (var candidate in owner.Reader.GetTypeDefinition(current.Handle).GetFields())
                {
                    var field = owner.Reader.GetFieldDefinition(candidate);
                    if (owner.Reader.StringComparer.Equals(field.Name, name))
                    {
                        definition = field;
                        break;
                    }
                }
            }
        }
        var generated = name.StartsWith("<>", StringComparison.Ordinal) || declaringType is { IsGenerated: true } or { IsSerializerContext: true };
        return assembly.FieldReferences[token] = new(scope, typeName, name, type,
            definition is null || definition.Value.Attributes.HasFlag(FieldAttributes.InitOnly),
            definition is not null && IsVisible(owner.Reader, definition.Value), generated);
    }

    // The instance fields that a copy of the object shares with it.
    public IEnumerable<(string Name, EffectType Type)> InstanceFields(EffectType type)
    {
        if (FindType(type) is not { } definition) yield break;
        var reader = definition.Assembly.Reader;
        foreach (var handle in reader.GetTypeDefinition(definition.Handle).GetFields())
        {
            var field = reader.GetFieldDefinition(handle);
            if (!field.Attributes.HasFlag(FieldAttributes.Static))
                yield return (reader.GetString(field.Name), field.DecodeSignature(definition.Assembly.Types, null).Substitute(type.Arguments, []));
        }
    }

    private static bool IsVisible(MetadataReader reader, FieldDefinition field)
        => (field.Attributes & FieldAttributes.FieldAccessMask) is FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem
           && MetadataOwners.IsVisible(reader, field.GetDeclaringType(), includeProtected: true);

    // A static field that nothing changes once its type is initialized: readonly, or out of reach for code outside the
    // scan and written by nothing in it but its own type's initializer.
    public static bool IsSettled(EffectFieldReference field, IReadOnlySet<(string Assembly, string Field)> written)
        => field.IsReadOnly || field.IsGenerated || !field.IsOpen && !written.Contains((field.Assembly, field.Key));

    public static bool IsOwnInitializer(EffectMethod method, EffectFieldReference field)
        => method.IsStaticConstructor
           && string.Equals(method.Assembly.Name, field.Assembly, StringComparison.Ordinal)
           && string.Equals(method.Type.Name, field.DeclaringType, StringComparison.Ordinal);

    private const int MaxSupertypes = 256;

    // Every base type and interface, with the arguments this type gives them.
    private IReadOnlyList<EffectType> Supertypes(EffectTypeDefinition type)
    {
        if (_supertypes.TryGetValue(type, out var known)) return known;
        var found = new List<EffectType>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<EffectType>();
        void Add(EffectTypeDefinition of, ImmutableArray<EffectType> arguments)
        {
            if (of.BaseType is not null) pending.Enqueue(of.BaseType.Substitute(arguments, []));
            foreach (var item in of.Interfaces) pending.Enqueue(item.Substitute(arguments, []));
        }
        Add(type, []);
        while (pending.TryDequeue(out var next) && found.Count < MaxSupertypes)
        {
            if (!seen.Add(next.Display)) continue;
            found.Add(next);
            if (FindType(next) is { } definition) Add(definition, next.Arguments);
        }
        return _supertypes[type] = found;
    }

    public bool IsSubtype(EffectTypeDefinition type, string superName)
        => string.Equals(type.Name, superName, StringComparison.Ordinal)
           || (type.SupertypeNames ??= Supertypes(type).Select(s => s.Name).ToHashSet(StringComparer.Ordinal)).Contains(superName)
           || type.IsDelegate && superName is "System.Delegate" or "System.ICloneable" or "System.Runtime.Serialization.ISerializable";

    // Whether a base type or an interface of the type lies outside the scan, so that its own bases are unknown.
    public bool HasUnknownBase(EffectTypeDefinition type)
        => type.HasUnknownBase ??= Supertypes(type).Any(s => s.Name is not ("System.Object" or "System.ValueType" or "System.Enum" or "System.Delegate" or "System.MulticastDelegate") && FindType(s) is null);

    // The method that runs when the call reaches an object of exactly this type.
    public EffectMethod? Implementation(EffectTypeDefinition type, EffectMethodReference called, EffectType? knownSuper = null)
    {
        var asSuper = knownSuper;
        if (asSuper is null)
        {
            var supertypes = Supertypes(type);
            asSuper = supertypes.FirstOrDefault(s => string.Equals(s.Display, called.DeclaringType.Display, StringComparison.Ordinal))
                ?? supertypes.FirstOrDefault(s => EffectType.CanBeSame(s, called.DeclaringType));
        }
        var declaringDef = called.Definition?.Type ?? FindType(called.DeclaringType);
        var isScannedClassCall = declaringDef is { IsInterface: false };
        for (var current = type; current is not null; current = FindType(current.BaseType))
        {
            if (DeclaredImplementation(current, asSuper ?? called.DeclaringType, called, declaringDef, isScannedClassCall) is { } found) return found;
        }
        return called.Definition is { HasBody: true } own ? own : null;
    }

    private static EffectMethod? DeclaredImplementation(
        EffectTypeDefinition type,
        EffectType asSuper,
        EffectMethodReference called,
        EffectTypeDefinition? declaringDef,
        bool isScannedClassCall)
    {
        foreach (var (declaration, body) in type.ExplicitImplementations)
        {
            if (string.Equals(declaration.Name, called.Name, StringComparison.Ordinal)
                && declaration.GenericArity == called.GenericArity
                && EffectType.CanBeSame(declaration.DeclaringType, asSuper) && SameParameters(declaration.DeclaredParameters, called.DeclaredParameters))
                return body;
        }
        if (type.IsInterface) return null;
        var allowNewSlot = !isScannedClassCall || !called.HasThis || ReferenceEquals(type, declaringDef);
        ImmutableArray<EffectType> substituted = default;
        foreach (var method in type.Methods)
        {
            if ((method.IsVirtual || !called.HasThis) && method.HasThis == called.HasThis && method.GenericArity == called.GenericArity
                && (allowNewSlot || !method.Attributes.HasFlag(MethodAttributes.NewSlot))
                && method.Parameters.Length == called.DeclaredParameters.Length
                && string.Equals(method.Name, called.Name, StringComparison.Ordinal))
            {
                if (substituted.IsDefault)
                    substituted = asSuper.Arguments.IsEmpty
                        ? called.DeclaredParameters
                        : [.. called.DeclaredParameters.Select(p => p.Substitute(asSuper.Arguments, []))];
                if (SameParameters(method.Parameters, substituted))
                    return method;
            }
        }
        return null;
    }

    private static bool SameParameters(ImmutableArray<EffectType> left, ImmutableArray<EffectType> right)
    {
        if (left.Length != right.Length) return false;
        for (var i = 0; i < left.Length; i++)
            if (!EffectType.CanBeSame(left[i], right[i])) return false;
        return true;
    }

    // The scanned methods that a virtual or interface call can reach, seen from the receiver's declared type.
    // Stops at MaxImplementations + 1 because callers ignore calls that fan out beyond MaxImplementations.
    public IReadOnlyList<EffectMethod> Implementations(EffectMethodReference called, EffectTypeDefinition? receiver)
    {
        var key = (called.Assembly, called.DeclaringType.Display, called.DeclaredKey, receiver?.Assembly.Name, receiver?.Name);
        if (_implementations.TryGetValue(key, out var known)) return known;
        var found = new List<EffectMethod>();
        var seen = new HashSet<EffectMethod>();
        if (receiver is not null && Implementation(receiver, called) is { } own && seen.Add(own))
            found.Add(own);
        foreach (var (type, asSuper) in _subtypes.GetValueOrDefault(called.DeclaringType.Name) ?? [])
        {
            if (!EffectType.CanBeSame(asSuper, called.DeclaringType)) continue;
            if (receiver is not null && !IsSubtype(type, receiver.Name)) continue;
            if (Implementation(type, called, asSuper) is { } method && seen.Add(method))
            {
                found.Add(method);
                if (found.Count > MaxImplementations) break;
            }
        }
        return _implementations[key] = found;
    }
}
