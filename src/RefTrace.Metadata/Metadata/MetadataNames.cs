using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace RefTrace.Metadata;

internal sealed class MetadataNames(MetadataReader reader) : ISignatureTypeProvider<string, object?>
{
    private readonly Dictionary<TypeDefinitionHandle, string> _typeDefs = [];
    private readonly Dictionary<TypeReferenceHandle, string> _typeRefs = [];
    private readonly Dictionary<TypeSpecificationHandle, string> _typeSpecs = [];
    private readonly Dictionary<TypeReferenceHandle, string> _refScopes = [];
    private readonly Dictionary<TypeSpecificationHandle, string> _specScopes = [];
    private readonly Dictionary<AssemblyReferenceHandle, string> _asmRefs = [];

    public string AssemblyName { get; } = reader.GetString(reader.GetAssemblyDefinition().Name);

    public string Type(EntityHandle handle) => handle.Kind switch
    {
        HandleKind.TypeDefinition => GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0),
        HandleKind.TypeReference => GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0),
        HandleKind.TypeSpecification => GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)handle, 0),
        _ => handle.Kind.ToString()
    };

    public (string Assembly, string Type, string Member) Method(EntityHandle handle)
    {
        if (handle.Kind == HandleKind.MethodSpecification)
            return Method(reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method);
        if (handle.Kind == HandleKind.MethodDefinition)
        {
            var method = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
            return (AssemblyName, Type(method.GetDeclaringType()), reader.GetString(method.Name));
        }
        if (handle.Kind == HandleKind.MemberReference)
        {
            var member = reader.GetMemberReference((MemberReferenceHandle)handle);
            return (Scope(member.Parent), Type(member.Parent), reader.GetString(member.Name));
        }
        throw new BadImageFormatException("A method instruction has an invalid metadata token.");
    }

    public (string Assembly, string Type, string Name, bool IsStatic, bool IsInitOnly) Field(EntityHandle handle)
    {
        if (handle.Kind == HandleKind.FieldDefinition)
        {
            var field = reader.GetFieldDefinition((FieldDefinitionHandle)handle);
            return (AssemblyName, Type(field.GetDeclaringType()), reader.GetString(field.Name),
                field.Attributes.HasFlag(FieldAttributes.Static), field.Attributes.HasFlag(FieldAttributes.InitOnly));
        }
        if (handle.Kind == HandleKind.MemberReference)
        {
            var member = reader.GetMemberReference((MemberReferenceHandle)handle);
            return (Scope(member.Parent), Type(member.Parent), reader.GetString(member.Name), false, false);
        }
        throw new BadImageFormatException("A field instruction has an invalid metadata token.");
    }

    public string Scope(EntityHandle handle)
    {
        if (handle.Kind == HandleKind.TypeReference)
        {
            var tr = (TypeReferenceHandle)handle;
            if (_refScopes.TryGetValue(tr, out var cached)) return cached;
            var scope = reader.GetTypeReference(tr).ResolutionScope;
            string result;
            if (scope.Kind == HandleKind.AssemblyReference)
            {
                var ar = (AssemblyReferenceHandle)scope;
                if (!_asmRefs.TryGetValue(ar, out result!))
                    _asmRefs[ar] = result = reader.GetString(reader.GetAssemblyReference(ar).Name);
            }
            else if (scope.Kind == HandleKind.TypeReference)
            {
                result = Scope(scope);
            }
            else
            {
                result = AssemblyName;
            }
            return _refScopes[tr] = result;
        }
        if (handle.Kind == HandleKind.TypeSpecification)
        {
            var ts = (TypeSpecificationHandle)handle;
            if (_specScopes.TryGetValue(ts, out var cached)) return cached;
            var blob = reader.GetBlobReader(reader.GetTypeSpecification(ts).Signature);
            var result = "unknown";
            while (blob.RemainingBytes > 0)
            {
                var code = blob.ReadSignatureTypeCode();
                if (code is SignatureTypeCode.RequiredModifier or SignatureTypeCode.OptionalModifier)
                {
                    _ = blob.ReadTypeHandle();
                    continue;
                }
                if (code is SignatureTypeCode.GenericTypeInstance or SignatureTypeCode.SZArray or SignatureTypeCode.Array
                    or SignatureTypeCode.ByReference or SignatureTypeCode.Pointer or SignatureTypeCode.Pinned)
                {
                    continue;
                }
                if (code == SignatureTypeCode.TypeHandle)
                    result = Scope(blob.ReadTypeHandle());
                break;
            }
            return _specScopes[ts] = result;
        }
        return AssemblyName;
    }

    private Dictionary<EntityHandle, string>? _memberOwners;

    public string Owner(EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.AssemblyDefinition:
                return AssemblyName;
            case HandleKind.TypeDefinition:
                return Type(handle);
            case HandleKind.MethodDefinition:
                var method = Method(handle);
                return method.Type + "." + method.Member;
            case HandleKind.FieldDefinition:
                var field = Field(handle);
                return field.Type + "." + field.Name;
            case HandleKind.PropertyDefinition or HandleKind.EventDefinition or HandleKind.Parameter:
                return ResolveMemberOwner(handle);
            default:
                return handle.Kind + "#" + MetadataTokens.GetToken(handle).ToString("x8", CultureInfo.InvariantCulture);
        }
    }

    private string ResolveMemberOwner(EntityHandle handle)
    {
        if (_memberOwners is null)
        {
            var map = new Dictionary<EntityHandle, string>();
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var typeDef = reader.GetTypeDefinition(typeHandle);
                var typeName = Type(typeHandle);
                foreach (var propHandle in typeDef.GetProperties())
                    map[propHandle] = typeName + "." + reader.GetString(reader.GetPropertyDefinition(propHandle).Name);
                foreach (var eventHandle in typeDef.GetEvents())
                    map[eventHandle] = typeName + "." + reader.GetString(reader.GetEventDefinition(eventHandle).Name);
                foreach (var methodHandle in typeDef.GetMethods())
                {
                    var methodDef = reader.GetMethodDefinition(methodHandle);
                    var methodPrefix = typeName + "." + reader.GetString(methodDef.Name);
                    foreach (var paramHandle in methodDef.GetParameters())
                    {
                        var param = reader.GetParameter(paramHandle);
                        var paramName = reader.GetString(param.Name);
                        map[paramHandle] = param.SequenceNumber == 0
                            ? methodPrefix + ".return"
                            : paramName.Length > 0 ? methodPrefix + "(" + paramName + ")" : methodPrefix + "(#" + param.SequenceNumber.ToString(CultureInfo.InvariantCulture) + ")";
                    }
                }
            }
            _memberOwners = map;
        }
        return _memberOwners.TryGetValue(handle, out var owner)
            ? owner
            : handle.Kind + "#" + MetadataTokens.GetToken(handle).ToString("x8", CultureInfo.InvariantCulture);
    }

    public static string NamespaceOf(string metadataTypeName)
    {
        var plus = metadataTypeName.IndexOf('+');
        var outer = plus >= 0 ? metadataTypeName[..plus] : metadataTypeName;
        var dot = outer.LastIndexOf('.');
        return dot > 0 ? outer[..dot] : "";
    }

    public string GetTypeFromDefinition(MetadataReader metadata, TypeDefinitionHandle handle, byte rawTypeKind)
    {
        if (_typeDefs.TryGetValue(handle, out var cached)) return cached;
        var type = metadata.GetTypeDefinition(handle);
        var declaring = type.GetDeclaringType();
        var name = !declaring.IsNil
            ? GetTypeFromDefinition(metadata, declaring, 0) + "+" + metadata.GetString(type.Name)
            : PeMetadata.Qualified(metadata.GetString(type.Namespace), metadata.GetString(type.Name));
        return _typeDefs[handle] = name;
    }

    public string GetTypeFromReference(MetadataReader metadata, TypeReferenceHandle handle, byte rawTypeKind)
    {
        if (_typeRefs.TryGetValue(handle, out var cached)) return cached;
        var type = metadata.GetTypeReference(handle);
        var name = type.ResolutionScope.Kind == HandleKind.TypeReference
            ? GetTypeFromReference(metadata, (TypeReferenceHandle)type.ResolutionScope, 0) + "+" + metadata.GetString(type.Name)
            : PeMetadata.Qualified(metadata.GetString(type.Namespace), metadata.GetString(type.Name));
        return _typeRefs[handle] = name;
    }

    public string GetTypeFromSpecification(MetadataReader metadata, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        => _typeSpecs.TryGetValue(handle, out var cached)
            ? cached
            : _typeSpecs[handle] = metadata.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[]";
    public string GetByReferenceType(string elementType) => elementType + "&";
    public string GetFunctionPointerType(MethodSignature<string> signature) => "method-pointer";
    public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => genericType;
    public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;
    public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;
    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
    public string GetPinnedType(string elementType) => elementType;
    public string GetPointerType(string elementType) => elementType + "*";
    public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
    public string GetSZArrayType(string elementType) => elementType + "[]";
}
