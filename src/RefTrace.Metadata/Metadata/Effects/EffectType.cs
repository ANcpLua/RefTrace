using System.Collections.Immutable;
using System.Reflection.Metadata;

namespace RefTrace.Metadata;

internal enum EffectTypeKind
{
    Primitive,
    Named,
    Array,
    ByReference,
    Pointer,
    FunctionPointer,
    TypeParameter,
    MethodParameter
}

// A type as signatures spell it, with its generic arguments: they tell two overloads apart, and which of the values
// in a collection a read can have returned.
internal sealed class EffectType(EffectTypeKind kind, string name, string assembly = "", bool isValueType = false,
    ImmutableArray<EffectType> arguments = default, int position = 0)
{
    public EffectTypeKind Kind { get; } = kind;
    // The definition's metadata name; for an array, a reference or a pointer the element's.
    public string Name { get; } = name;
    public string Assembly { get; } = assembly;
    public bool IsValueType { get; } = isValueType;
    public ImmutableArray<EffectType> Arguments { get; } = arguments.IsDefault ? [] : arguments;
    public int Position { get; } = position;
    public bool IsInitOnlyReturn { get; private init; }

    public EffectType? Element => Kind is EffectTypeKind.Array or EffectTypeKind.ByReference or EffectTypeKind.Pointer ? Arguments[0] : null;
    public bool IsParameter => Kind is EffectTypeKind.TypeParameter or EffectTypeKind.MethodParameter;
    public bool IsVoid => Kind == EffectTypeKind.Primitive && Name == "System.Void";

    // Nothing reachable from such a value can be written to.
    public bool IsImmutableLeaf => Kind == EffectTypeKind.Primitive && Name is not ("System.Object" or "System.TypedReference")
        || Kind == EffectTypeKind.FunctionPointer;

    public string Display => field ??= Kind switch
    {
        // int[] and int[,] are different types, and two overloads can differ in nothing else.
        EffectTypeKind.Array => Arguments[0].Display + "[" + (Position == 1 ? "*" : new(',', Math.Max(0, Position - 1))) + "]",
        EffectTypeKind.ByReference => Arguments[0].Display + "&",
        EffectTypeKind.Pointer => Arguments[0].Display + "*",
        _ => Arguments.IsEmpty ? Name : Name + "<" + string.Join(",", Arguments.Select(a => a.Display)) + ">"
    };

    public bool HasPointer()
    {
        if (Kind is EffectTypeKind.Pointer or EffectTypeKind.FunctionPointer) return true;
        for (var i = 0; i < Arguments.Length; i++)
            if (Arguments[i].HasPointer()) return true;
        return false;
    }

    // Matches MetadataNames's signature formatting so EffectMethod.Signature needs no separate signature decode.
    public string ReportName => field ??= Kind switch
    {
        EffectTypeKind.Primitive => Name.StartsWith("System.", StringComparison.Ordinal) ? Name["System.".Length..] : Name,
        EffectTypeKind.Array => Arguments[0].ReportName + "[]",
        EffectTypeKind.ByReference => Arguments[0].ReportName + "&",
        EffectTypeKind.Pointer => Arguments[0].ReportName + "*",
        EffectTypeKind.FunctionPointer => "method-pointer",
        _ => Name
    };

    public static EffectType SystemArray { get; } = new(EffectTypeKind.Named, "System.Array", "System.Runtime");
    public static EffectType Primitive(string name) => new(EffectTypeKind.Primitive, name);
    // Two different types met where branches of the code join: any type can be behind the value.
    public static EffectType Mixed { get; } = new(EffectTypeKind.TypeParameter, "?", position: int.MaxValue);
    // Rank 0 is the ordinary array T[]; T[,] has rank 2.
    public static EffectType ArrayOf(EffectType element, int rank = 0) => new(EffectTypeKind.Array, element.Name, arguments: [element], position: rank);
    public static EffectType ReferenceTo(EffectType element) => new(EffectTypeKind.ByReference, element.Name, arguments: [element]);
    public EffectType AsInitOnlyReturn() => new(Kind, Name, Assembly, IsValueType, Arguments, Position) { IsInitOnlyReturn = true };

    public EffectType Substitute(ImmutableArray<EffectType> typeArguments, ImmutableArray<EffectType> methodArguments)
    {
        if (typeArguments.IsDefaultOrEmpty && methodArguments.IsDefaultOrEmpty) return this;
        switch (Kind)
        {
            case EffectTypeKind.TypeParameter:
                return !typeArguments.IsDefault && Position < typeArguments.Length ? typeArguments[Position] : this;
            case EffectTypeKind.MethodParameter:
                return !methodArguments.IsDefault && Position < methodArguments.Length ? methodArguments[Position] : this;
        }
        if (Arguments.IsEmpty) return this;
        var substituted = Arguments;
        var isChanged = false;
        for (var i = 0; i < Arguments.Length; i++)
        {
            var argument = Arguments[i].Substitute(typeArguments, methodArguments);
            if (ReferenceEquals(argument, Arguments[i])) continue;
            substituted = substituted.SetItem(i, argument);
            isChanged = true;
        }
        return !isChanged ? this : new(Kind, Element is null ? Name : substituted[0].Name, Assembly, IsValueType, substituted, Position);
    }

    // Whether two spellings can name the same type; a type parameter can stand for any type.
    public static bool CanBeSame(EffectType left, EffectType right)
    {
        if (left.IsParameter || right.IsParameter) return true;
        if (left.Kind != right.Kind || !string.Equals(left.Name, right.Name, StringComparison.Ordinal) && left.Element is null
            || left.Arguments.Length != right.Arguments.Length || left.Kind == EffectTypeKind.Array && left.Position != right.Position) return false;
        for (var i = 0; i < left.Arguments.Length; i++)
            if (!CanBeSame(left.Arguments[i], right.Arguments[i])) return false;
        return true;
    }

    public override string ToString() => Display;
}

internal sealed class EffectTypeProvider(MetadataNames names) : ISignatureTypeProvider<EffectType, object?>
{
    private const byte ValueTypeKind = 0x11;
    private static readonly ImmutableArray<EffectType> TypeParameters = [.. Enumerable.Range(0, 16).Select(i => new EffectType(EffectTypeKind.TypeParameter, "!" + i, position: i))];
    private static readonly ImmutableArray<EffectType> MethodParameters = [.. Enumerable.Range(0, 16).Select(i => new EffectType(EffectTypeKind.MethodParameter, "!!" + i, position: i))];
    private readonly Dictionary<(EntityHandle Handle, bool IsValueType), EffectType> _named = [];

    public EffectType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        => Named(handle, rawTypeKind == ValueTypeKind, names.AssemblyName);

    public EffectType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        => Named(handle, rawTypeKind == ValueTypeKind, names.Scope(handle));

    private EffectType Named(EntityHandle handle, bool isValueType, string assembly)
    {
        if (_named.TryGetValue((handle, isValueType), out var known)) return known;
        var name = names.Type(handle);
        // A primitive named as a call's declaring type is the same type as the one a signature encodes in one byte.
        var type = IsPrimitiveName(name) ? EffectType.Primitive(name) : new(EffectTypeKind.Named, name, assembly, isValueType);
        return _named[(handle, isValueType)] = type;
    }

    private static bool IsPrimitiveName(string name) => name is "System.String" or "System.Boolean" or "System.Char" or "System.SByte"
        or "System.Byte" or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64"
        or "System.Single" or "System.Double" or "System.IntPtr" or "System.UIntPtr" or "System.Object" or "System.Void";

    public EffectType GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

    public EffectType GetPrimitiveType(PrimitiveTypeCode typeCode) => EffectType.Primitive("System." + typeCode);
    public EffectType GetGenericInstantiation(EffectType genericType, ImmutableArray<EffectType> typeArguments)
        => new(EffectTypeKind.Named, genericType.Name, genericType.Assembly, genericType.IsValueType, typeArguments);
    public EffectType GetSZArrayType(EffectType elementType) => EffectType.ArrayOf(elementType);
    public EffectType GetArrayType(EffectType elementType, ArrayShape shape) => EffectType.ArrayOf(elementType, shape.Rank);
    public EffectType GetByReferenceType(EffectType elementType) => EffectType.ReferenceTo(elementType);
    public EffectType GetPointerType(EffectType elementType) => new(EffectTypeKind.Pointer, elementType.Name, arguments: [elementType]);
    public EffectType GetPinnedType(EffectType elementType) => elementType;
    public EffectType GetFunctionPointerType(MethodSignature<EffectType> signature) 
        => new(EffectTypeKind.FunctionPointer, $"method-pointer({string.Join(",", signature.ParameterTypes.Select(p => p.Display))}){signature.ReturnType.Display}");
    public EffectType GetGenericTypeParameter(object? genericContext, int index)
        => index < TypeParameters.Length ? TypeParameters[index] : new(EffectTypeKind.TypeParameter, "!" + index, position: index);
    public EffectType GetGenericMethodParameter(object? genericContext, int index)
        => index < MethodParameters.Length ? MethodParameters[index] : new(EffectTypeKind.MethodParameter, "!!" + index, position: index);
    public EffectType GetModifiedType(EffectType modifier, EffectType unmodifiedType, bool isRequired)
        => modifier.Name == "System.Runtime.CompilerServices.IsExternalInit" ? unmodifiedType.AsInitOnlyReturn() : unmodifiedType;
}
