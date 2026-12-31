using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;

namespace RefTrace.Metadata;

// Text is what the method does, written so that a rebuild of the same source gives the same text.
// IsGenerated: the compiler wrote the member (a record's Equals, an auto-property's accessor, a constructor that only
// calls its base). InGeneratedType: a source generator wrote the whole type.
internal sealed record MethodBody(string Signature, string Text, bool IsGenerated, bool InGeneratedType, bool HasStateMachine, bool HasRuntimeAsync)
{
    // The same async method is another program under runtime-async=on, so a difference between the two says nothing.
    public bool IsComparableTo(MethodBody other)
        => !(HasStateMachine && !HasRuntimeAsync && other is { HasRuntimeAsync: true, HasStateMachine: false }
             || HasRuntimeAsync && !HasStateMachine && other is { HasStateMachine: true, HasRuntimeAsync: false });
}

// Brings each method into a normal form: tokens become names and values, short opcodes their long form, jumps distances.
// A lambda, a local function and the MoveNext of a state machine are part of the method they are written in, and what
// the compiler named itself (<>c__DisplayClass4_0, <count>5__2) is numbered in the order of its use, because those names
// hold ordinals that any member above can shift.
internal sealed class MethodBodyReader : ISignatureTypeProvider<string, object?>
{
    internal const int RuntimeAsyncFlag = 0x2000;
    private const string LineOfCaller = "System.Runtime.CompilerServices.CallerLineNumberAttribute";
    private const string PathOfCaller = "System.Runtime.CompilerServices.CallerFilePathAttribute";

    private static readonly FrozenDictionary<ILOpCode, string> s_longNames = Enum.GetValues<ILOpCode>().ToFrozenDictionary(static code => code, static code => code switch
    {
        >= ILOpCode.Ldarg_0 and <= ILOpCode.Ldarg_3 => "ldarg",
        >= ILOpCode.Ldloc_0 and <= ILOpCode.Ldloc_3 => "ldloc",
        >= ILOpCode.Stloc_0 and <= ILOpCode.Stloc_3 => "stloc",
        >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4 => "ldc.i4",
        _ when code.ToString() is var name && name.EndsWith("_s", StringComparison.Ordinal) => name[..^2].ToLowerInvariant(),
        _ => code.ToString().Replace('_', '.').ToLowerInvariant()
    });

    private readonly PEReader _pe;
    private readonly MetadataReader _reader;
    private readonly MetadataNames _names;
    private readonly Dictionary<string, StateMachineOwner> _stateMachines;
    private readonly Dictionary<MethodDefinitionHandle, MethodDefinitionHandle> _moveNext = [];
    private readonly Dictionary<MethodDefinitionHandle, ImmutableArray<string?>> _callerParameters = [];
    private readonly Dictionary<TypeDefinitionHandle, MadeUp> _nameKinds = [];
    private readonly CallGraphBuilder.SignatureProvider _signatures;

    // For the method at hand: the numbers given to the compiler's names and to the nested functions, and the state
    // machine whose MoveNext is being read with the method it belongs to.
    private readonly Dictionary<string, int> _numbers = new(StringComparer.Ordinal);
    private readonly Dictionary<MethodDefinitionHandle, int> _functions = [];
    private MethodDefinitionHandle _machineOwner;
    private bool _hasStateMachine;
    private bool _hasRuntimeAsync;

    private MethodBodyReader(PEReader pe)
    {
        _pe = pe;
        (_reader, _names) = PeMetadata.OpenMetadata(pe, "A method body comparison needs a managed assembly.");
        _signatures = new(_names);
        _stateMachines = MetadataOwners.StateMachineOwners(_reader, _names);
        foreach (var handle in _reader.TypeDefinitions)
        {
            if (!_stateMachines.TryGetValue(_names.Type(handle), out var owner)) continue;
            foreach (var method in _reader.GetTypeDefinition(handle).GetMethods())
                if (_reader.StringComparer.Equals(_reader.GetMethodDefinition(method).Name, "MoveNext")) _moveNext[owner.Handle] = method;
        }
    }

    public static Dictionary<string, MethodBody> Read(byte[] bytes, string typePattern)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var pe = new PEReader(stream);
        var reader = new MethodBodyReader(pe);
        var bodies = new List<MethodBody>();
        foreach (var handle in reader._reader.TypeDefinitions)
        {
            if (!PeMetadata.MatchesType(reader._names.Type(handle), typePattern) || !MetadataOwners.IsWritten(reader._reader, reader._names, handle, reader._stateMachines)) continue;
            var inGeneratedType = MetadataOwners.IsFromSourceGenerator(reader._reader, reader._names, handle);
            foreach (var method in reader._reader.GetTypeDefinition(handle).GetMethods())
                if (reader.Describe(method, inGeneratedType) is { } body) bodies.Add(body);
        }
        // Two files can each have a `file class` of the same name. Which of the two comes first depends on their folders.
        return bodies.GroupBy(static body => body.Signature, StringComparer.Ordinal).ToDictionary(static same => same.Key,
            static same => same.First() with { Text = string.Join('\n', same.Select(static body => body.Text).Order(StringComparer.Ordinal)) }, StringComparer.Ordinal);
    }

    private bool Has(CustomAttributeHandleCollection attributes, string type)
        => attributes.Any(a => _names.Method(_reader.GetCustomAttribute(a).Constructor).Type == type);

    private MethodBody? Describe(MethodDefinitionHandle handle, bool inGeneratedType)
    {
        var method = _reader.GetMethodDefinition(handle);
        var name = _reader.GetString(method.Name);
        // <Main>$ holds the top-level statements. Every other such name is the compiler's: a lambda, a local function,
        // <Clone>$ and the <Main> that waits for an async one. A delegate's Invoke is the runtime's.
        if ((name.StartsWith('<') && name != "<Main>$") || (method.ImplAttributes & MethodImplAttributes.CodeTypeMask) == MethodImplAttributes.Runtime) return null;
        if (!CallGraphBuilder.TryResolveMethodId(_reader, _names, _signatures, handle, out var id)) return null;
        _numbers.Clear();
        _functions.Clear();
        _machineOwner = default;
        _hasStateMachine = _hasRuntimeAsync = false;
        var text = new StringBuilder();
        Write(handle, text);
        return new(EffectMethod.WithoutFileHash(id.FullDisplayName), text.ToString(),
            Has(method.GetCustomAttributes(), "System.Runtime.CompilerServices.CompilerGeneratedAttribute") || (name == ".ctor" && OnlyCallsBase(text)),
            inGeneratedType, _hasStateMachine, _hasRuntimeAsync);
    }

    // The constructor of a class that has none: this, the base's constructor, return.
    private static bool OnlyCallsBase(StringBuilder text)
        => text.ToString().Split('\n') is ["instance Void()", "ldarg 0", var call, "ret", ""] && call.StartsWith("call ", StringComparison.Ordinal) && call.EndsWith("::.ctor() Void", StringComparison.Ordinal);

    private void Write(MethodDefinitionHandle handle, StringBuilder text)
    {
        var method = _reader.GetMethodDefinition(handle);
        var signature = method.DecodeSignature(this, null);
        text.Append(signature.Header.IsInstance ? "instance " : "static ").Append(Dispatch(method.Attributes)).Append(signature.ReturnType).Append('(').AppendJoin(',', signature.ParameterTypes).Append(")\n");
        // [MethodImpl(MethodImplOptions.Synchronized)]: every call takes a lock.
        if (method.ImplAttributes.HasFlag(MethodImplAttributes.Synchronized)) text.Append("synchronized\n");
        // The pattern of a [GeneratedRegex] stands in its attribute, and the generated body only names a type.
        foreach (var attribute in method.GetCustomAttributes().Select(_reader.GetCustomAttribute))
            if (_names.Method(attribute.Constructor).Type == "System.Text.RegularExpressions.GeneratedRegexAttribute")
                text.Append("regex ").Append(Convert.ToHexStringLower(_reader.GetBlobBytes(attribute.Value))).Append('\n');
        if (method.Attributes.HasFlag(MethodAttributes.PinvokeImpl) && method.GetImport() is { Module.IsNil: false } import)
        {
            text.Append("extern ").Append(_reader.GetString(_reader.GetModuleReference(import.Module).Name)).Append(' ')
                .Append(_reader.GetString(import.Name)).Append(' ').Append(import.Attributes).Append('\n');
        }
        if (((int)method.ImplAttributes & RuntimeAsyncFlag) != 0) _hasRuntimeAsync = true;
        var outer = _machineOwner;
        if (_moveNext.TryGetValue(handle, out var moveNext))
        {
            _machineOwner = handle;
            if (!Has(method.GetCustomAttributes(), "System.Runtime.CompilerServices.IteratorStateMachineAttribute")) _hasStateMachine = true;
            method = _reader.GetMethodDefinition(moveNext);
        }
        if (method.RelativeVirtualAddress == 0) text.Append("no body\n");
        else WriteBody(_pe.GetMethodBody(method.RelativeVirtualAddress), text);
        _machineOwner = outer;
    }

    // Which method a call through the base class reaches: `override` and `new virtual` can have the same body. The compiler
    // makes each method that implements an interface virtual, final and newslot, and nobody wrote that.
    private static string Dispatch(MethodAttributes attributes)
        => (attributes & (MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.Final | MethodAttributes.Abstract)) is var slot
           && slot is 0 or (MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.Final) ? "" : $"{slot} ";

    private void WriteBody(MethodBodyBlock body, StringBuilder text)
    {
        var il = body.GetILContent();
        // Debug builds are full of nop and of jumps to the next instruction. Neither does anything.
        IlOperation[] real = [.. IlReader.Decode(il.AsSpan()).Where(static o => o.Code != ILOpCode.Nop)];
        IlOperation[] kept = [.. real.Where((o, i) => o.Code is not (ILOpCode.Br or ILOpCode.Br_s) || IndexAt(real, o.Operand) != i + 1)];
        // [SkipLocalsInit], also when it stands on the type or the module. A small method without variables never has the switch.
        if (!body.LocalVariablesInitialized && (!body.LocalSignature.IsNil || Array.Exists(kept, static o => o.Code == ILOpCode.Localloc))) text.Append("variables not cleared\n");
        var filledIn = FilledInByCompiler(kept);
        var locals = new Dictionary<int, int>();
        for (var i = 0; i < kept.Length; i++)
        {
            var (offset, code, operand, targets) = kept[i];
            text.Append(s_longNames[code]);
            switch (code)
            {
                case ILOpCode.Switch:
                    text.Append(' ').AppendJoin(',', targets!.Select(t => IndexAt(kept, t) - i));
                    break;
                case >= ILOpCode.Br_s and <= ILOpCode.Blt_un or ILOpCode.Leave or ILOpCode.Leave_s:
                    Append(IndexAt(kept, operand) - i);
                    break;
                case >= ILOpCode.Ldarg_0 and <= ILOpCode.Ldarg_3:
                    Append(code - ILOpCode.Ldarg_0);
                    break;
                case ILOpCode.Ldarg or ILOpCode.Ldarg_s or ILOpCode.Ldarga or ILOpCode.Ldarga_s or ILOpCode.Starg or ILOpCode.Starg_s:
                    Append(operand);
                    break;
                case >= ILOpCode.Ldloc_0 and <= ILOpCode.Ldloc_3:
                    Append(Local(code - ILOpCode.Ldloc_0));
                    break;
                case >= ILOpCode.Stloc_0 and <= ILOpCode.Stloc_3:
                    Append(Local(code - ILOpCode.Stloc_0));
                    break;
                case ILOpCode.Ldloc or ILOpCode.Ldloc_s or ILOpCode.Ldloca or ILOpCode.Ldloca_s or ILOpCode.Stloc or ILOpCode.Stloc_s:
                    Append(Local(operand));
                    break;
                case >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4_8 when !filledIn.Contains(i):
                    Append(code - ILOpCode.Ldc_i4_0);
                    break;
                case ILOpCode.Ldc_i4 or ILOpCode.Ldc_i4_s when !filledIn.Contains(i):
                    Append(operand);
                    break;
                // Decode keeps the low half of these, and 1.0 and 2.0 differ only in the high one.
                case ILOpCode.Ldc_i8 or ILOpCode.Ldc_r8:
                    text.Append(' ').Append(BinaryPrimitives.ReadInt64LittleEndian(il.AsSpan(offset + 1, 8)).ToString("x16", CultureInfo.InvariantCulture));
                    break;
                case ILOpCode.Ldc_r4:
                    text.Append(' ').Append(operand.ToString("x8", CultureInfo.InvariantCulture));
                    break;
                case ILOpCode.Ldstr when !filledIn.Contains(i):
                    text.Append(" \"").Append(_reader.GetUserString((UserStringHandle)MetadataTokens.Handle(operand)).Replace("\\", @"\\", StringComparison.Ordinal)
                        .Replace("\n", "\\n", StringComparison.Ordinal)).Append('"');
                    break;
                case ILOpCode.Unaligned:
                    Append(operand);
                    break;
                case ILOpCode.Calli:
                    text.Append(' ').Append(Signature(_reader.GetStandaloneSignature((StandaloneSignatureHandle)MetadataTokens.Handle(operand)).DecodeMethodSignature(this, null)));
                    break;
                default:
                    if (IlReader.ClassifyOperand((int)code) is IlOperandKind.Method or IlOperandKind.Field or IlOperandKind.Type or IlOperandKind.Token)
                        WriteEntity(MetadataTokens.EntityHandle(operand), text.Append(' '));
                    break;
            }
            text.Append('\n');
        }
        foreach (var region in body.ExceptionRegions)
        {
            text.Append(region.Kind).Append(' ').Append(IndexAt(kept, region.TryOffset)).Append("..").Append(IndexAt(kept, region.TryOffset + region.TryLength))
                .Append(' ').Append(IndexAt(kept, region.HandlerOffset)).Append("..").Append(IndexAt(kept, region.HandlerOffset + region.HandlerLength));
            if (region.Kind == ExceptionRegionKind.Filter) text.Append(' ').Append(IndexAt(kept, region.FilterOffset));
            if (!region.CatchType.IsNil) text.Append(' ').Append(TypeName(region.CatchType));
            text.Append('\n');
        }

        void Append(int number) => text.Append(' ').Append(number);
        // A renamed or moved local variable is the same variable: its number is the order of its first use.
        int Local(int slot) => locals.TryGetValue(slot, out var number) ? number : locals[slot] = locals.Count;
    }

    // The index of the first instruction at or behind an offset.
    private static int IndexAt(IlOperation[] operations, int offset)
    {
        var (low, high) = (0, operations.Length);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (operations[middle].Offset < offset) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    // [CallerLineNumber] and [CallerFilePath] put a number and a path in front of the call, and both move with every line
    // that is added above and every folder the source lies in. Only a method of this assembly shows these attributes.
    private HashSet<int> FilledInByCompiler(IlOperation[] operations)
    {
        var filledIn = new HashSet<int>();
        for (var call = 0; call < operations.Length; call++)
        {
            if (operations[call].Code is not (ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Newobj)) continue;
            var parameters = CallerParameters(MetadataTokens.EntityHandle(operations[call].Operand));
            for (var (parameter, at) = (parameters.Length - 1, call - 1); parameter >= 0 && at >= 0; parameter--, at = StartOfValue(operations, at) - 1)
            {
                var isNumber = operations[at].Code is >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4;
                if ((isNumber || operations[at].Code == ILOpCode.Ldstr) && parameters[parameter] == (isNumber ? LineOfCaller : PathOfCaller)) filledIn.Add(at);
            }
        }
        return filledIn;
    }

    // The first instruction of the value that lies on the stack behind the last one, or 0 when a jump is in between.
    private int StartOfValue(IlOperation[] operations, int last)
    {
        var missing = 1;
        for (var at = last; at >= 0; at--)
        {
            var code = operations[at].Code;
            if (operations[at].Targets is not null || code is >= ILOpCode.Br_s and <= ILOpCode.Blt_un or ILOpCode.Leave or ILOpCode.Leave_s or ILOpCode.Ret or ILOpCode.Throw or ILOpCode.Rethrow or ILOpCode.Calli) return 0;
            var (pops, pushes) = code is ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Newobj ? CallEffect(code, MetadataTokens.EntityHandle(operations[at].Operand)) : IlReader.StackEffect(code);
            missing += pops - pushes;
            if (missing == 0) return at;
        }
        return 0;
    }

    private (int Pops, int Pushes) CallEffect(ILOpCode code, EntityHandle called)
    {
        if (called.Kind == HandleKind.MethodSpecification) called = _reader.GetMethodSpecification((MethodSpecificationHandle)called).Method;
        var signature = called.Kind == HandleKind.MethodDefinition
            ? _reader.GetMethodDefinition((MethodDefinitionHandle)called).DecodeSignature(_names, null)
            : _reader.GetMemberReference((MemberReferenceHandle)called).DecodeMethodSignature(_names, null);
        return code == ILOpCode.Newobj
            ? (signature.ParameterTypes.Length, 1)
            : (signature.ParameterTypes.Length + (signature.Header.IsInstance ? 1 : 0), signature.ReturnType == nameof(PrimitiveTypeCode.Void) ? 0 : 1);
    }

    // For each parameter which of the two attributes it has; empty when it has none or lies in another assembly.
    private ImmutableArray<string?> CallerParameters(EntityHandle called)
    {
        var definition = DefinitionOf(called);
        if (definition.IsNil) return [];
        if (_callerParameters.TryGetValue(definition, out var known)) return known;
        var parameters = new string?[_reader.GetMethodDefinition(definition).DecodeSignature(this, null).ParameterTypes.Length];
        foreach (var parameter in _reader.GetMethodDefinition(definition).GetParameters().Select(_reader.GetParameter))
        {
            if (parameter.SequenceNumber == 0 || parameter.SequenceNumber > parameters.Length) continue;
            parameters[parameter.SequenceNumber - 1] = Has(parameter.GetCustomAttributes(), LineOfCaller) ? LineOfCaller
                : Has(parameter.GetCustomAttributes(), PathOfCaller) ? PathOfCaller
                : null;
        }
        return _callerParameters[definition] = Array.Exists(parameters, static p => p is not null) ? ImmutableCollectionsMarshal.AsImmutableArray(parameters) : [];
    }

    // The definition of a method of this assembly. Inside a generic type even its own members are named by a reference to
    // an instantiation.
    private MethodDefinitionHandle DefinitionOf(EntityHandle handle)
    {
        if (handle.Kind == HandleKind.MethodSpecification) handle = _reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
        if (handle.Kind == HandleKind.MethodDefinition) return (MethodDefinitionHandle)handle;
        if (handle.Kind != HandleKind.MemberReference) return default;
        var member = _reader.GetMemberReference((MemberReferenceHandle)handle);
        var type = TypeDefinitionOf(member.Parent);
        if (type.IsNil || member.GetKind() != MemberReferenceKind.Method) return default;
        var parameters = member.DecodeMethodSignature(_names, null).ParameterTypes;
        return _reader.GetTypeDefinition(type).GetMethods().FirstOrDefault(m => _reader.GetMethodDefinition(m) is var candidate
            && _reader.GetString(candidate.Name) == _reader.GetString(member.Name)
            && candidate.DecodeSignature(_names, null).ParameterTypes.SequenceEqual(parameters, StringComparer.Ordinal));
    }

    private TypeDefinitionHandle TypeDefinitionOf(EntityHandle type)
    {
        if (type.Kind == HandleKind.TypeDefinition) return (TypeDefinitionHandle)type;
        if (type.Kind != HandleKind.TypeSpecification) return default;
        var blob = _reader.GetBlobReader(_reader.GetTypeSpecification((TypeSpecificationHandle)type).Signature);
        if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return default;
        _ = blob.ReadByte();
        return blob.ReadTypeHandle() is { Kind: HandleKind.TypeDefinition } definition ? (TypeDefinitionHandle)definition : default;
    }

    private void WriteEntity(EntityHandle handle, StringBuilder text)
    {
        if (handle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
        {
            text.Append(TypeName(handle));
            return;
        }
        if (handle.Kind == HandleKind.FieldDefinition || (handle.Kind == HandleKind.MemberReference && _reader.GetMemberReference((MemberReferenceHandle)handle).GetKind() == MemberReferenceKind.Field))
        {
            text.Append(FieldName(handle));
            return;
        }
        ImmutableArray<string> arguments = handle.Kind == HandleKind.MethodSpecification
            ? _reader.GetMethodSpecification((MethodSpecificationHandle)handle).DecodeSignature(this, null)
            : [];
        var definition = DefinitionOf(handle);
        if (!definition.IsNil && IsPartOfMethod(_reader.GetMethodDefinition(definition))) WriteFunction(definition, text);
        else text.Append(MethodName(handle));
        if (!arguments.IsEmpty) text.Append('<').AppendJoin(',', arguments).Append('>');
    }

    // A lambda, a local function, the <>n__0 through which an async method or a lambda calls a method of its base class, or
    // a method of a type that the compiler made for the method at hand, such as the <>m__Finally1 that holds what an
    // iterator does in a finally block.
    private bool IsPartOfMethod(MethodDefinition method)
        => NameKind(method.GetDeclaringType()) == MadeUp.Numbered
           || (_reader.GetString(method.Name) is ['<', ..] name && (name.Contains(">b__", StringComparison.Ordinal) || name.Contains(">g__", StringComparison.Ordinal) || name.StartsWith("<>n__", StringComparison.Ordinal)));

    // It stands with its whole body where it is used first, and with its number after that.
    private void WriteFunction(MethodDefinitionHandle function, StringBuilder text)
    {
        var isKnown = _functions.TryGetValue(function, out var number);
        if (!isKnown) _functions[function] = number = _functions.Count;
        text.Append("function ").Append(number);
        if (isKnown) return;
        text.Append(" {\n");
        Write(function, text);
        text.Append('}');
    }

    private string MethodName(EntityHandle handle)
    {
        if (handle.Kind == HandleKind.MethodSpecification) handle = _reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
        if (handle.Kind == HandleKind.MethodDefinition)
        {
            var method = _reader.GetMethodDefinition((MethodDefinitionHandle)handle);
            return $"{TypeName(method.GetDeclaringType())}::{_reader.GetString(method.Name)}{Signature(method.DecodeSignature(this, null))}";
        }
        var member = _reader.GetMemberReference((MemberReferenceHandle)handle);
        return $"{TypeName(member.Parent)}::{_reader.GetString(member.Name)}{Signature(member.DecodeMethodSignature(this, null))}";
    }

    private static string Signature(MethodSignature<string> signature)
        => $"{(signature.Header.CallingConvention == SignatureCallingConvention.Default ? "" : signature.Header.CallingConvention)}({string.Join(',', signature.ParameterTypes)}) {signature.ReturnType}";

    private string FieldName(EntityHandle handle)
    {
        var (parent, name, type) = handle.Kind == HandleKind.FieldDefinition
            ? _reader.GetFieldDefinition((FieldDefinitionHandle)handle) is var field ? ((EntityHandle)field.GetDeclaringType(), _reader.GetString(field.Name), field.DecodeSignature(this, null)) : default
            : _reader.GetMemberReference((MemberReferenceHandle)handle) is var member ? (member.Parent, _reader.GetString(member.Name), member.DecodeFieldSignature(this, null)) : default;
        var definition = TypeDefinitionOf(parent);
        if (definition.IsNil || NameKind(definition) != MadeUp.Numbered) return $"{TypeName(parent)}::{name} {type}";
        // The parameters of an async method or iterator are fields of its state machine. They were stored outside the
        // text that is read here, so a number by first use would hide it when a - b becomes b - a.
        if (ParameterOfOwner(definition, name) is { } parameter) return "parameter " + parameter.ToString(CultureInfo.InvariantCulture);
        return Number(_names.Type(definition) + "::" + name);
    }

    private int? ParameterOfOwner(TypeDefinitionHandle type, string field)
    {
        if (_machineOwner.IsNil || !_stateMachines.TryGetValue(_names.Type(type), out var owner) || owner.Handle != _machineOwner) return null;
        var name = field.StartsWith("<>3__", StringComparison.Ordinal) ? field[5..] : field;
        foreach (var parameter in _reader.GetMethodDefinition(_machineOwner).GetParameters().Select(_reader.GetParameter))
            if (parameter.SequenceNumber > 0 && _reader.StringComparer.Equals(parameter.Name, name)) return parameter.SequenceNumber;
        return null;
    }

    private string Number(string name) => "#" + (_numbers.TryGetValue(name, out var number) ? number : _numbers[name] = _numbers.Count).ToString(CultureInfo.InvariantCulture);

    // --- Type names ----------------------------------------------------------------------------------------------

    // Which part of a compiler-made type's name can be compared. Stable: <PrivateImplementationDetails> names its data by
    // content, and <>z__ReadOnlyArray and <>y__InlineArray2 mean the same in every assembly. Anonymous: only the names of
    // its properties are written by a person.
    private enum MadeUp { No, Stable, Anonymous, Numbered }

    private MadeUp NameKind(TypeDefinitionHandle handle)
    {
        if (_nameKinds.TryGetValue(handle, out var kind)) return kind;
        for (var current = handle; !current.IsNil; current = _reader.GetTypeDefinition(current).GetDeclaringType())
        {
            var name = _reader.GetString(_reader.GetTypeDefinition(current).Name);
            if (!name.StartsWith('<') || MetadataOwners.IsFileLocal(name)) continue;
            kind = name.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal) || name.StartsWith("<>z__", StringComparison.Ordinal) || name.StartsWith("<>y__", StringComparison.Ordinal) ? MadeUp.Stable
                : name.StartsWith("<>f__AnonymousType", StringComparison.Ordinal) ? MadeUp.Anonymous
                : MadeUp.Numbered;
        }
        return _nameKinds[handle] = kind;
    }

    private string TypeName(EntityHandle handle) => handle.Kind switch
    {
        HandleKind.TypeDefinition => GetTypeFromDefinition(_reader, (TypeDefinitionHandle)handle, 0),
        HandleKind.TypeReference => GetTypeFromReference(_reader, (TypeReferenceHandle)handle, 0),
        HandleKind.TypeSpecification => GetTypeFromSpecification(_reader, null, (TypeSpecificationHandle)handle, 0),
        _ => handle.Kind.ToString()
    };

    public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => NameKind(handle) switch
    {
        MadeUp.Numbered => Number(_names.Type(handle)),
        MadeUp.Anonymous => $"anonymous{{{string.Join(',', reader.GetTypeDefinition(handle).GetProperties().Select(p => reader.GetString(reader.GetPropertyDefinition(p).Name)))}}}",
        _ => EffectMethod.WithoutFileHash(_names.Type(handle))
    };

    public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => _names.GetTypeFromReference(reader, handle, rawTypeKind);
    public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => $"{genericType}<{string.Join(',', typeArguments)}>";
    public string GetFunctionPointerType(MethodSignature<string> signature) => "delegate*" + Signature(signature);
    public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[{new string(',', shape.Rank - 1)}]";
    public string GetSZArrayType(string elementType) => elementType + "[]";
    public string GetByReferenceType(string elementType) => elementType + "&";
    public string GetPointerType(string elementType) => elementType + "*";
    public string GetPinnedType(string elementType) => elementType;
    // unmanaged[Cdecl, SuppressGCTransition] stands as modifiers of the type that the function pointer returns.
    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired)
        => modifier.StartsWith("System.Runtime.CompilerServices.CallConv", StringComparison.Ordinal) ? $"{unmodifiedType} {modifier}" : unmodifiedType;
    public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index.ToString(CultureInfo.InvariantCulture);
    public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index.ToString(CultureInfo.InvariantCulture);
    public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
}
