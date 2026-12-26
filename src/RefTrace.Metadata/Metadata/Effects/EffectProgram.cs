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

internal sealed partial class EffectMethod(int index, EffectTypeDefinition type, MethodDefinitionHandle handle, string name, MethodDefinition definition,
    MethodSignature<EffectType> signature, string reportSignature, IReadOnlySet<string> attributes, bool hasPointerSignature, ImmutableArray<string?> parameterNames,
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
    public string Signature { get; } = $"{type.Name}.{name}({reportSignature})";
    // Tells overloads apart that Signature spells alike, because it leaves out generic arguments.
    public string Identity => Type.Assembly.Name + "|" + Type.Name + "|" + Key;

    // The name of a file-local type holds a hash of its file's path, which differs between two checkouts of one source.
    public static string WithoutFileHash(string identity) => FileHash().Replace(identity, "");

    [GeneratedRegex("(?<=<[^<>|]*>F)[0-9A-Fa-f]{16,}(?=__)")]
    private static partial Regex FileHash();

    public bool HasBody => BodyAddress != 0;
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
}

// A method as a call names it: the declaring type with its arguments, the signature in the definition's terms.
internal sealed class EffectMethodReference(string assembly, EffectType declaringType, string name, MethodSignature<EffectType> signature,
    ImmutableArray<EffectType> methodArguments, EffectMethod? definition)
{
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
    // What is known of the method when it lies outside the scan, for a call on its declaring type.
    public ExternalCall Known => field ??= new(this, DeclaringType);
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
    private readonly Dictionary<(string Declaring, string Key, string? Receiver), IReadOnlyList<EffectMethod>> _implementations = [];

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
        if (!pe.HasMetadata)
            throw new InspectionException("unsupported-artifact", $"IL analysis requires a managed PE with metadata: {path}");
        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly)
            throw new InspectionException("unsupported-artifact", $"Expected an assembly manifest: {path}");
        var names = new MetadataNames(reader);
        if (_assemblies.Find(a => string.Equals(a.Name, names.AssemblyName, StringComparison.Ordinal)) is { } twin)
            throw new InspectionException("invalid-argument", $"Two inputs are the same assembly {names.AssemblyName}: {twin.SourcePath} and {path}.");
        _assemblies.Add(new(pe, reader, names, path));
    }

    internal static string MethodKey(string name, MethodSignature<EffectType> signature)
        => name + (signature.GenericParameterCount == 0 ? "" : "``" + signature.GenericParameterCount.ToString(CultureInfo.InvariantCulture))
           + "(" + string.Join(",", signature.ParameterTypes.Select(p => p.Display)) + ")" + signature.ReturnType.Display;

    private void LoadTypes(EffectAssembly assembly)
    {
        var reader = assembly.Reader;
        var stateMachines = MetadataOwners.StateMachineOwners(reader, assembly.Names);
        var collector = new TypeCollector(reader, assembly.Names);
        foreach (var handle in reader.TypeDefinitions)
        {
            var definition = reader.GetTypeDefinition(handle);
            var name = assembly.Names.Type(handle);
            var baseType = definition.BaseType.IsNil ? null : assembly.TypeOf(definition.BaseType);
            var type = new EffectTypeDefinition(assembly, handle, name, definition.Attributes, baseType?.Name is "System.ValueType" or "System.Enum",
                IsGenerated(reader, assembly.Names, handle, stateMachines) || EffectTypeDefinition.IsCoverage(name), baseType,
                [.. definition.GetInterfaceImplementations().Select(i => assembly.TypeOf(reader.GetInterfaceImplementation(i).Interface))]);
            _types[(assembly.Name, name)] = type;
            foreach (var methodHandle in definition.GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                var methodName = reader.GetString(method.Name);
                var signature = method.DecodeSignature(assembly.Types, null);
                var attributes = method.GetCustomAttributes()
                    .Select(a => assembly.Names.Method(reader.GetCustomAttribute(a).Constructor).Type).ToHashSet(StringComparer.Ordinal);
                _ = collector.CollectFromMethodSignature(method);
                var parameterNames = new string?[signature.ParameterTypes.Length];
                var outParameters = new HashSet<int>();
                foreach (var parameterHandle in method.GetParameters())
                {
                    var parameter = reader.GetParameter(parameterHandle);
                    if (parameter.SequenceNumber < 1 || parameter.SequenceNumber > parameterNames.Length) continue;
                    parameterNames[parameter.SequenceNumber - 1] = reader.GetString(parameter.Name);
                    if (parameter.Attributes.HasFlag(ParameterAttributes.Out) && !parameter.Attributes.HasFlag(ParameterAttributes.In))
                        outParameters.Add(parameter.SequenceNumber - 1);
                }
                var item = new EffectMethod(Methods.Count, type, methodHandle, methodName, method, signature,
                    string.Join(",", method.DecodeSignature(assembly.Names, null).ParameterTypes), attributes, collector.SawPointerType,
                    [.. parameterNames], outParameters);
                Methods.Add(item);
                type.Methods.Add(item);
                type.MethodsByKey[item.Key] = item;
                assembly.Methods[methodHandle] = item;
            }
        }
    }

    // Written by the compiler, or nested in something that is.
    private static bool IsGenerated(MetadataReader reader, MetadataNames names, TypeDefinitionHandle handle, Dictionary<string, StateMachineOwner> stateMachines)
    {
        for (var current = handle; !current.IsNil; current = reader.GetTypeDefinition(current).GetDeclaringType())
        {
            if (stateMachines.ContainsKey(names.Type(current))) return true;
            if (MetadataOwners.IsCompilerGenerated(reader, names, current) && !IsWrittenByHand(reader, names, reader.GetTypeDefinition(current))) return true;
        }
        return false;
    }

    // A file-local type, unless a source generator says that it wrote it, as the one for regular expressions does.
    private static bool IsWrittenByHand(MetadataReader reader, MetadataNames names, TypeDefinition type)
        => IsFileLocal(reader.GetString(type.Name)) && !type.GetCustomAttributes()
            .Any(a => names.Method(reader.GetCustomAttribute(a).Constructor).Type == "System.CodeDom.Compiler.GeneratedCodeAttribute");

    // `file class Deleter` is compiled as <Orders>F1B2…__Deleter: the angle brackets hold its file's name.
    private static bool IsFileLocal(string name)
        => name.StartsWith('<') && name.IndexOf(">F", StringComparison.Ordinal) is > 0 and var hash
           && name.IndexOf("__", hash, StringComparison.Ordinal) is var end && end > hash + 2 && name.AsSpan(hash + 2, end - hash - 2).IndexOfAnyExcept(s_hexadecimal) < 0;

    private static readonly System.Buffers.SearchValues<char> s_hexadecimal = System.Buffers.SearchValues.Create("0123456789ABCDEFabcdef");

    private void LinkStateMachines(EffectAssembly assembly)
    {
        foreach (var (stateMachine, owner) in MetadataOwners.StateMachineOwners(assembly.Reader, assembly.Names))
        {
            if (FindType(assembly.Name, stateMachine)?.Methods.Find(m => m.Name == "MoveNext") is not { } body) continue;
            body.StateMachineOwner = assembly.Methods[owner.Handle];
            body.StateMachineOwner.StateMachineBody = body;
        }
    }

    private void LoadExplicitImplementations(EffectAssembly assembly)
    {
        foreach (var type in _types.Values.Where(t => t.Assembly == assembly))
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
            if (declaringType is not null)
            {
                owner = declaringType.Assembly;
                foreach (var candidate in owner.Reader.GetTypeDefinition(declaringType.Handle).GetFields())
                {
                    var field = owner.Reader.GetFieldDefinition(candidate);
                    if (owner.Reader.StringComparer.Equals(field.Name, name)) definition = field;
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
    {
        if ((field.Attributes & FieldAttributes.FieldAccessMask) is not (FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem)) return false;
        for (var type = field.GetDeclaringType(); !type.IsNil; type = reader.GetTypeDefinition(type).GetDeclaringType())
        {
            if ((reader.GetTypeDefinition(type).Attributes & TypeAttributes.VisibilityMask)
                is not (TypeAttributes.Public or TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem)) return false;
        }
        return true;
    }

    // A static field that nothing changes once its type is initialized: readonly, or out of reach for code outside the
    // scan and written by nothing in it but its own type's initializer.
    public static bool IsSettled(EffectFieldReference field, IReadOnlySet<(string Assembly, string Field)> written)
        => field.IsReadOnly || field.IsGenerated || !field.IsOpen && !written.Contains((field.Assembly, field.Key));

    public static bool IsOwnInitializer(EffectMethod method, EffectFieldReference field)
        => method.IsStaticConstructor && string.Equals(method.Type.Name, field.DeclaringType, StringComparison.Ordinal);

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
        while (pending.TryDequeue(out var next))
        {
            if (!seen.Add(next.Display)) continue;
            found.Add(next);
            if (FindType(next) is { } definition) Add(definition, next.Arguments);
        }
        return _supertypes[type] = found;
    }

    public bool IsSubtype(EffectTypeDefinition type, string superName)
        => string.Equals(type.Name, superName, StringComparison.Ordinal)
           || (type.SupertypeNames ??= Supertypes(type).Select(s => s.Name).ToHashSet(StringComparer.Ordinal)).Contains(superName);

    // Whether a base type or an interface of the type lies outside the scan, so that its own bases are unknown.
    public bool HasUnknownBase(EffectTypeDefinition type)
        => type.HasUnknownBase ??= Supertypes(type).Any(s => s.Name is not ("System.Object" or "System.ValueType" or "System.Enum") && FindType(s) is null);

    // The method that runs when the call reaches an object of exactly this type.
    public EffectMethod? Implementation(EffectTypeDefinition type, EffectMethodReference called)
    {
        var asSuper = Supertypes(type).FirstOrDefault(s => string.Equals(s.Name, called.DeclaringType.Name, StringComparison.Ordinal));
        for (var current = type; current is not null; current = FindType(current.BaseType))
        {
            if (DeclaredImplementation(current, asSuper ?? called.DeclaringType, called) is { } found) return found;
        }
        return called.Definition is { HasBody: true } own ? own : null;
    }

    private static EffectMethod? DeclaredImplementation(EffectTypeDefinition type, EffectType asSuper, EffectMethodReference called)
    {
        foreach (var (declaration, body) in type.ExplicitImplementations)
        {
            if (string.Equals(declaration.Name, called.Name, StringComparison.Ordinal)
                && EffectType.CanBeSame(declaration.DeclaringType, asSuper) && SameParameters(declaration.DeclaredParameters, called.DeclaredParameters))
                return body;
        }
        if (type.IsInterface) return null;
        foreach (var method in type.Methods)
        {
            if ((method.IsVirtual || !called.HasThis) && method.HasThis == called.HasThis && method.GenericArity == called.GenericArity
                && string.Equals(method.Name, called.Name, StringComparison.Ordinal)
                && SameParameters(method.Parameters, [.. called.DeclaredParameters.Select(p => p.Substitute(asSuper.Arguments, []))]))
                return method;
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
    public IReadOnlyList<EffectMethod> Implementations(EffectMethodReference called, EffectTypeDefinition? receiver)
    {
        var key = (called.DeclaringType.Display, called.Name + "``" + called.GenericArity.ToString(CultureInfo.InvariantCulture)
            + "(" + string.Join(",", called.DeclaredParameters.Select(p => p.Display)) + ")", receiver?.Name);
        if (_implementations.TryGetValue(key, out var known)) return known;
        var found = new List<EffectMethod>();
        if (receiver is not null && Implementation(receiver, called) is { } own) found.Add(own);
        foreach (var (type, asSuper) in _subtypes.GetValueOrDefault(called.DeclaringType.Name) ?? [])
        {
            if (!EffectType.CanBeSame(asSuper, called.DeclaringType)) continue;
            if (receiver is not null && !IsSubtype(type, receiver.Name)) continue;
            if (Implementation(type, called) is { } method && !found.Contains(method)) found.Add(method);
        }
        return _implementations[key] = found;
    }
}
