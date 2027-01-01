using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;

namespace RefTrace.Metadata;

internal sealed record StateMachineOwner(string Type, string MethodName, MethodDefinitionHandle Handle)
{
    public string QualifiedMethod => Type + "." + MethodName;
}

internal static class MetadataOwners
{
    // Top-level types must be Public; nested types must be NestedPublic (or also NestedFamily/NestedFamORAssem when includeProtected is true).
    public static bool IsVisible(MetadataReader reader, TypeDefinitionHandle handle, bool includeProtected = true)
    {
        var current = handle;
        while (!current.IsNil)
        {
            var def = reader.GetTypeDefinition(current);
            var visibility = def.Attributes & TypeAttributes.VisibilityMask;
            var declaring = def.GetDeclaringType();
            if (declaring.IsNil)
                return visibility == TypeAttributes.Public;
            var allowed = visibility == TypeAttributes.NestedPublic
                || (includeProtected && visibility is TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem);
            if (!allowed) return false;
            current = declaring;
        }
        return false;
    }

    // An async or iterator method compiled to a state machine keeps its body in a generated MoveNext.
    // The declaring method names that type in AsyncStateMachine, IteratorStateMachine or
    // AsyncIteratorStateMachine; runtime-async methods have no state machine and keep their own body.
    public static Dictionary<string, StateMachineOwner> StateMachineOwners(MetadataReader reader, MetadataNames names)
    {
        var owners = new Dictionary<string, StateMachineOwner>(StringComparer.Ordinal);
        foreach (var handle in reader.MethodDefinitions)
        {
            foreach (var attributeHandle in reader.GetMethodDefinition(handle).GetCustomAttributes())
            {
                var attribute = reader.GetCustomAttribute(attributeHandle);
                if (names.Method(attribute.Constructor).Type is not ("System.Runtime.CompilerServices.AsyncStateMachineAttribute"
                    or "System.Runtime.CompilerServices.IteratorStateMachineAttribute"
                    or "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute")) continue;
                var stateMachine = PeMetadata.ReadFirstStringArgument(reader, attribute, "Invalid state-machine attribute prolog.");
                if (stateMachine is not null)
                {
                    var owner = names.Method(handle);
                    owners.TryAdd(stateMachine, new(owner.Type, owner.Member, handle));
                }
            }
        }
        return owners;
    }

    private static readonly System.Buffers.SearchValues<char> s_hexadecimal =
        System.Buffers.SearchValues.Create("0123456789ABCDEFabcdef");

    // `file class Deleter` is compiled as <Orders>F1B2…__Deleter: the angle brackets hold its file's name.
    public static bool IsFileLocal(string name)
        => name.StartsWith('<') && name.IndexOf(">F", StringComparison.Ordinal) is > 0 and var hash
           && name.IndexOf("__", hash, StringComparison.Ordinal) is var end && end > hash + 2
           && name.AsSpan(hash + 2, end - hash - 2).IndexOfAnyExcept(s_hexadecimal) < 0;

    // A file-local type, unless a source generator says that it wrote it, as the one for regular expressions does.
    public static bool IsHandWrittenFileLocal(MetadataReader reader, MetadataNames names, TypeDefinition definition)
        => IsFileLocal(reader.GetString(definition.Name)) && !definition.GetCustomAttributes()
            .Any(a => names.Method(reader.GetCustomAttribute(a).Constructor).Type == "System.CodeDom.Compiler.GeneratedCodeAttribute");

    // The class Roslyn synthesizes for top-level statements carries [CompilerGenerated],
    // yet its <Main>$ body and any partial class Program members are user-written code.
    private static bool IsTopLevelProgram(MetadataReader reader, TypeDefinition definition)
        => definition.GetDeclaringType().IsNil
           && definition.GetMethods().Any(m => reader.StringComparer.Equals(reader.GetMethodDefinition(m).Name, "<Main>$"));

    public static bool IsCompilerGenerated(MetadataReader reader, MetadataNames names, TypeDefinitionHandle handle)
    {
        var definition = reader.GetTypeDefinition(handle);
        if (IsHandWrittenFileLocal(reader, names, definition))
            return false;

        var name = reader.GetString(definition.Name);
        if (name is "<Module>" or "<PrivateImplementationDetails>"
            || name.StartsWith("<>", StringComparison.Ordinal)
            || name.StartsWith("<", StringComparison.Ordinal))
            return true;

        if (IsTopLevelProgram(reader, definition))
            return false;

        foreach (var attributeHandle in definition.GetCustomAttributes())
        {
            var attributeType = names.Method(reader.GetCustomAttribute(attributeHandle).Constructor).Type;
            if (attributeType is "System.Runtime.CompilerServices.CompilerGeneratedAttribute"
                or "Microsoft.CodeAnalysis.EmbeddedAttribute")
                return true;
        }
        return false;
    }

    // Written by a person or a source generator, and not made up by the compiler. The class around top-level statements
    // carries [CompilerGenerated], and what it holds is written all the same.
    public static bool IsWritten(MetadataReader reader, MetadataNames names, TypeDefinitionHandle handle, IReadOnlyDictionary<string, StateMachineOwner> stateMachines)
        => LogicalDeclaredType(reader, names, handle, stateMachines) == names.Type(handle);

    public static bool IsFromSourceGenerator(MetadataReader reader, MetadataNames names, TypeDefinitionHandle handle)
    {
        for (var current = handle; !current.IsNil; current = reader.GetTypeDefinition(current).GetDeclaringType())
        {
            if (reader.GetTypeDefinition(current).GetCustomAttributes()
                .Any(a => names.Method(reader.GetCustomAttribute(a).Constructor).Type == "System.CodeDom.Compiler.GeneratedCodeAttribute")) return true;
        }
        return false;
    }

    // Walks enclosing declaring types for compiler-generated nested types (state machines, closure display classes,
    // and nested helpers inside compiler-generated collection-expression types such as <>z__ReadOnlySingleElementList`1+Enumerator).
    // Returns null for top-level compiler infrastructure types (<Module>, <PrivateImplementationDetails>, EmbeddedAttribute, <>z__*).
    public static string? LogicalDeclaredType(MetadataReader reader, MetadataNames names, TypeDefinitionHandle handle,
        IReadOnlyDictionary<string, StateMachineOwner> stateMachines)
    {
        var fullName = names.Type(handle);
        if (stateMachines.TryGetValue(fullName, out var owner))
            return owner.Type;

        // Walk from outermost to innermost so a non-attributed nested type inside a compiler-generated parent
        // (e.g. <>z__ReadOnlySingleElementList`1+Enumerator) inherits its parent's compiler-generated status.
        var chain = new List<TypeDefinitionHandle>();
        var current = handle;
        while (!current.IsNil)
        {
            chain.Add(current);
            current = reader.GetTypeDefinition(current).GetDeclaringType();
        }
        chain.Reverse();

        string? logical = null;
        foreach (var item in chain)
        {
            var itemName = names.Type(item);
            if (stateMachines.TryGetValue(itemName, out var nestedOwner))
                return nestedOwner.Type;
            if (IsCompilerGenerated(reader, names, item))
                return logical;
            logical = itemName;
        }
        return logical;
    }
}

// Collects every named TypeDefinition / TypeReference reachable inside a metadata signature
// (generic arguments, arrays, pointers, byrefs, function pointers, custom modifiers), ignoring PrimitiveTypeCode.
// The returned list is reused across calls to avoid per-item allocations; callers consume it immediately.
internal sealed class TypeCollector(MetadataReader reader, MetadataNames names) : ISignatureTypeProvider<byte, object?>
{
    private readonly List<(string Assembly, string Type)> _collected = [];

    public IReadOnlyList<(string Assembly, string Type)> CollectFromHandle(EntityHandle handle)
    {
        _collected.Clear();
        VisitEntity(handle);
        return _collected;
    }

    public IReadOnlyList<(string Assembly, string Type)> CollectFromField(FieldDefinition field)
    {
        _collected.Clear();
        _ = field.DecodeSignature(this, null);
        return _collected;
    }

    public IReadOnlyList<(string Assembly, string Type)> CollectFromMethodSignature(MethodDefinition method)
    {
        _collected.Clear();
        _ = method.DecodeSignature(this, null);
        return _collected;
    }

    public IReadOnlyList<(string Assembly, string Type)> CollectFromMemberReference(MemberReference member)
    {
        _collected.Clear();
        VisitEntity(member.Parent);
        var kind = member.GetKind();
        if (kind == MemberReferenceKind.Method)
            _ = member.DecodeMethodSignature(this, null);
        else if (kind == MemberReferenceKind.Field)
            _ = member.DecodeFieldSignature(this, null);
        return _collected;
    }

    public IReadOnlyList<(string Assembly, string Type)> CollectFromMethodSpecification(MethodSpecification specification)
    {
        _collected.Clear();
        _ = specification.DecodeSignature(this, null);
        if (specification.Method.Kind == HandleKind.MemberReference)
        {
            var member = reader.GetMemberReference((MemberReferenceHandle)specification.Method);
            VisitEntity(member.Parent);
            _ = member.DecodeMethodSignature(this, null);
        }
        else if (specification.Method.Kind == HandleKind.MethodDefinition)
        {
            var def = reader.GetMethodDefinition((MethodDefinitionHandle)specification.Method);
            VisitEntity(def.GetDeclaringType());
            _ = def.DecodeSignature(this, null);
        }
        return _collected;
    }

    public IReadOnlyList<(string Assembly, string Type)> CollectFromLocalSignature(StandaloneSignatureHandle handle)
    {
        _collected.Clear();
        if (!handle.IsNil)
            _ = reader.GetStandaloneSignature(handle).DecodeLocalSignature(this, null);
        return _collected;
    }

    private void VisitEntity(EntityHandle handle)
    {
        if (handle.IsNil) return;
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
                _collected.Add((names.AssemblyName, names.GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0)));
                break;
            case HandleKind.TypeReference:
                _collected.Add((names.Scope(handle), names.GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0)));
                break;
            case HandleKind.TypeSpecification:
                _ = reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, null);
                break;
        }
    }

    public byte GetTypeFromDefinition(MetadataReader metadata, TypeDefinitionHandle handle, byte rawTypeKind)
    {
        _collected.Add((names.AssemblyName, names.GetTypeFromDefinition(metadata, handle, rawTypeKind)));
        return 0;
    }

    public byte GetTypeFromReference(MetadataReader metadata, TypeReferenceHandle handle, byte rawTypeKind)
    {
        _collected.Add((names.Scope(handle), names.GetTypeFromReference(metadata, handle, rawTypeKind)));
        return 0;
    }

    public byte GetTypeFromSpecification(MetadataReader metadata, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        => metadata.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

    public byte GetArrayType(byte elementType, ArrayShape shape) => 0;
    public byte GetByReferenceType(byte elementType) => 0;
    public byte GetFunctionPointerType(MethodSignature<byte> signature) => 0;
    public byte GetGenericInstantiation(byte genericType, ImmutableArray<byte> typeArguments) => 0;
    public byte GetGenericMethodParameter(object? genericContext, int index) => 0;
    public byte GetGenericTypeParameter(object? genericContext, int index) => 0;
    public byte GetModifiedType(byte modifier, byte unmodifiedType, bool isRequired) => 0;
    public byte GetPinnedType(byte elementType) => 0;
    public byte GetPointerType(byte elementType) => 0;
    public byte GetPrimitiveType(PrimitiveTypeCode typeCode) => 0;
    public byte GetSZArrayType(byte elementType) => 0;
}
