using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using RefTrace.Core;

namespace RefTrace.Metadata;

// Decode signatures from metadata only. No target assembly or attribute is loaded.
internal sealed class ApiSurface(MetadataReader reader) : ISignatureTypeProvider<ApiSurface.SignatureType, ApiSurface.Context>, ICustomAttributeTypeProvider<ApiSurface.SignatureType>
{
    internal sealed record Context(string[] TypeParameters, string[] MethodParameters);

    // A byref wraps its referent. A function pointer's return type may itself be a byref.
    internal sealed record SignatureType(string Text, SignatureType? Referent = null, bool IsFunctionPointer = false)
    {
        public string PostfixOperand => IsFunctionPointer ? "(" + Text + ")" : Text;
        public SignatureType Modified(string modifier) => new(PostfixOperand + modifier, Referent?.Modified(modifier));
        public override string ToString() => Text;
    }

    private sealed record DeclaredParameter(ApiParameter Report, SignatureType Type)
    {
        public string Declaration => (Type.Referent is { } referent ? Report.Passing + " " + referent.Text : Type.Text)
            + (Report.Name.Length == 0 ? "" : " " + Report.Name);
    }

    // The declaration an extension member came from: the block's type parameters and its receiver.
    private sealed record Extension(Context Context, DeclaredParameter? Receiver, IReadOnlyList<ApiGenericParameter> GenericParameters);

    private const string RequiresUnsafeAttribute = "System.Diagnostics.CodeAnalysis.RequiresUnsafeAttribute";
    private const string RequiresLocationAttribute = "System.Runtime.CompilerServices.RequiresLocationAttribute";
    private const string ByRefLikeAttribute = "System.Runtime.CompilerServices.IsByRefLikeAttribute";
    private const string ExperimentalAttribute = "System.Diagnostics.CodeAnalysis.ExperimentalAttribute";
    private const string ObsoleteAttribute = "System.ObsoleteAttribute";
    private const string CompilerFeatureRequiredAttribute = "System.Runtime.CompilerServices.CompilerFeatureRequiredAttribute";

    // What [Experimental] and [Obsolete] say about a symbol. A member inherits what its type says.
    private sealed record Stability(string? Experimental, string? Obsolete, bool? ObsoleteIsError)
    {
        public Stability Under(Stability outer) => new(Experimental ?? outer.Experimental,
            Obsolete ?? outer.Obsolete, Obsolete is null ? outer.ObsoleteIsError : ObsoleteIsError);
    }
    private readonly MetadataNames _names = new(reader);
    private readonly int? _memorySafetyRules = PeMetadata.MemorySafetyRulesVersion(reader);

    private Stability StabilityOf(IEnumerable<CustomAttributeHandleCollection> collections)
    {
        var attributes = collections.SelectMany(collection => collection).Select(reader.GetCustomAttribute)
            .Select(attribute => (Name: _names.Method(attribute.Constructor).Type, Attribute: attribute)).ToArray();
        string? experimental = null, obsolete = null;
        bool? error = null;
        // The compiler adds [Obsolete(..., error: true)] next to [CompilerFeatureRequired] to keep older
        // compilers away from ref structs and required members. That is no statement about the API.
        var compilerGate = attributes.Any(item => item.Name == CompilerFeatureRequiredAttribute);
        foreach (var (name, attribute) in attributes)
        {
            if (name == ExperimentalAttribute)
                experimental = attribute.DecodeValue(this).FixedArguments is [{ Value: string id }, ..] ? id : "";
            else if (name == ObsoleteAttribute && !compilerGate)
            {
                var arguments = attribute.DecodeValue(this).FixedArguments;
                obsolete = arguments is [{ Value: string message }, ..] ? message : "";
                error = arguments is [_, { Value: true }] ? true : null;
            }
        }
        return new(experimental, obsolete, error);
    }

    private Stability StabilityOf(TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var own = StabilityOf([type.GetCustomAttributes()]);
        return type.GetDeclaringType().IsNil ? own : own.Under(StabilityOf(type.GetDeclaringType()));
    }

    public ImmutableArray<ApiType> Read(string pattern)
    {
        var result = new List<ApiType>();
        foreach (var handle in reader.TypeDefinitions)
        {
            if (!Visible(handle) || IsExtensionScaffolding(handle)) continue;
            var name = GetTypeFromDefinition(reader, handle, 0).Text;
            if (!System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: false)) continue;
            var type = reader.GetTypeDefinition(handle);
            var context = new Context(Names(type.GetGenericParameters()), []);
            var baseType = type.BaseType.IsNil ? null : Type(type.BaseType, context);
            var stability = StabilityOf(handle);
            var members = Members(type, context, extensionOf: null, stability);
            // C# 14 extension blocks compile to a nested grouping type whose members carry the declarations.
            foreach (var nested in type.GetNestedTypes().Where(IsExtensionGrouping))
                members.AddRange(ExtensionMembers(reader.GetTypeDefinition(nested), stability));
            var kind = (type.Attributes & TypeAttributes.Interface) != 0 ? "interface" : baseType switch
            {
                "System.Enum" => "enum", "System.ValueType" => "struct", "System.MulticastDelegate" => "delegate", _ => "class"
            };
            var attributes = type.GetCustomAttributes().Select(reader.GetCustomAttribute)
                .ToLookup(attribute => _names.Method(attribute.Constructor).Type, StringComparer.Ordinal);
            var closed = attributes["System.Runtime.CompilerServices.IsClosedTypeAttribute"].ToArray();
            var layout = Layout(type, kind, attributes["System.Runtime.InteropServices.ExtendedLayoutAttribute"].ToArray());
            result.Add(new(name, kind, Generics(type.GetGenericParameters(), context), baseType,
                type.GetInterfaceImplementations().Select(h => Type(reader.GetInterfaceImplementation(h).Interface, context)).Order(StringComparer.Ordinal).ToImmutableArray(),
                members.OrderBy(m => m.Kind, StringComparer.Ordinal).ThenBy(m => m.Signature, StringComparer.Ordinal).ToImmutableArray())
            {
                Modifiers = Modifiers(type, kind, closed.Length != 0, attributes.Contains("System.Runtime.CompilerServices.IsReadOnlyAttribute"),
                    attributes.Contains(ByRefLikeAttribute)),
                ClosedDerivedTypes = closed.Length == 0 ? null : DerivedTypes(closed[0]),
                UnionCases = attributes.Contains("System.Runtime.CompilerServices.UnionAttribute") ? UnionCases(type, context) : null,
                Layout = layout,
                Notes = layout?.StartsWith("extended", StringComparison.Ordinal) == true
                    ? ExtendedLayoutNotes(type, layout, attributes.Contains(ByRefLikeAttribute)) : [],
                Experimental = stability.Experimental,
                Obsolete = stability.Obsolete,
                ObsoleteIsError = stability.ObsoleteIsError
            });
        }
        return result.OrderBy(t => t.Name, StringComparer.Ordinal).ToImmutableArray();
    }

    private List<ApiMember> Members(TypeDefinition type, Context typeContext, Func<CustomAttributeHandleCollection, Extension>? extensionOf,
        Stability ofType)
    {
        var members = new List<ApiMember>();
        var accessorMethods = new HashSet<MethodDefinitionHandle>();
        foreach (var propertyHandle in type.GetProperties())
        {
            var property = reader.GetPropertyDefinition(propertyHandle);
            var accessors = property.GetAccessors();
            var methods = new[] { accessors.Getter, accessors.Setter }.Where(h => !h.IsNil).ToArray();
            accessorMethods.UnionWith(methods);
            var visible = methods.Where(h => Visible(reader.GetMethodDefinition(h).Attributes)).ToArray();
            if (visible.Length == 0) continue;
            var extension = extensionOf?.Invoke(property.GetCustomAttributes());
            var context = extension?.Context ?? typeContext;
            var signature = property.DecodeSignature(this, context);
            var getter = !accessors.Getter.IsNil ? reader.GetMethodDefinition(accessors.Getter) : default;
            var parameterOwner = !accessors.Getter.IsNil ? getter : reader.GetMethodDefinition(accessors.Setter);
            var parameters = Parameters(signature.ParameterTypes, parameterOwner.GetParameters());
            var descriptions = new List<string>();
            AddAccessor(descriptions, accessors.Getter, "get", context);
            AddAccessor(descriptions, accessors.Setter, "set", context);
            members.Add(Member(reader.GetString(property.Name), "property", visible.Select(h => reader.GetMethodDefinition(h).Attributes),
                signature.ReturnType.Text, parameters, [], descriptions,
                RequiresUnsafe([property.GetCustomAttributes(), .. visible.Select(h => reader.GetMethodDefinition(h).GetCustomAttributes())]),
                extension, StabilityOf([property.GetCustomAttributes()]).Under(ofType)));
        }
        foreach (var eventHandle in type.GetEvents())
        {
            var definition = reader.GetEventDefinition(eventHandle);
            var accessors = definition.GetAccessors();
            var methods = new[] { accessors.Adder, accessors.Remover, accessors.Raiser }.Where(h => !h.IsNil).ToArray();
            accessorMethods.UnionWith(methods);
            var visible = methods.Where(h => Visible(reader.GetMethodDefinition(h).Attributes)).ToArray();
            if (visible.Length == 0) continue;
            var extension = extensionOf?.Invoke(definition.GetCustomAttributes());
            var context = extension?.Context ?? typeContext;
            var descriptions = new List<string>();
            AddAccessor(descriptions, accessors.Adder, "add", context);
            AddAccessor(descriptions, accessors.Remover, "remove", context);
            members.Add(Member(reader.GetString(definition.Name), "event", visible.Select(h => reader.GetMethodDefinition(h).Attributes),
                Type(definition.Type, context), [], [], descriptions,
                RequiresUnsafe([definition.GetCustomAttributes(), .. visible.Select(h => reader.GetMethodDefinition(h).GetCustomAttributes())]),
                extension, StabilityOf([definition.GetCustomAttributes()]).Under(ofType)));
        }
        foreach (var methodHandle in type.GetMethods())
        {
            var method = reader.GetMethodDefinition(methodHandle);
            if (!Visible(method.Attributes) || accessorMethods.Contains(methodHandle)) continue;
            var nameOfMethod = reader.GetString(method.Name);
            var extension = extensionOf?.Invoke(method.GetCustomAttributes());
            var methodContext = (extension?.Context ?? typeContext) with { MethodParameters = Names(method.GetGenericParameters()) };
            var signature = method.DecodeSignature(this, methodContext);
            members.Add(Member(nameOfMethod, nameOfMethod is ".ctor" or ".cctor" ? "constructor" : "method", [method.Attributes],
                signature.ReturnType.Text, Parameters(signature.ParameterTypes, method.GetParameters()),
                Generics(method.GetGenericParameters(), methodContext), [], RequiresUnsafe([method.GetCustomAttributes()]),
                extension, StabilityOf([method.GetCustomAttributes()]).Under(ofType),
                isExtensionMethod: extension is null && HasExtensionAttribute(method.GetCustomAttributes())));
        }
        foreach (var fieldHandle in type.GetFields())
        {
            var field = reader.GetFieldDefinition(fieldHandle);
            var access = field.Attributes & FieldAttributes.FieldAccessMask;
            if (access is not (FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem)) continue;
            var accessibility = access switch { FieldAttributes.Public => "public", FieldAttributes.Family => "protected", _ => "protected-internal" };
            var isStatic = (field.Attributes & FieldAttributes.Static) != 0;
            var fieldType = field.DecodeSignature(this, typeContext).Text;
            var fieldName = reader.GetString(field.Name);
            var requiresUnsafe = RequiresUnsafe([field.GetCustomAttributes()]);
            var modifier = (requiresUnsafe == true ? "unsafe " : "") + ((field.Attributes & FieldAttributes.Literal) != 0 ? "const "
                : (field.Attributes & FieldAttributes.InitOnly) != 0 ? "readonly " : "");
            var constant = Constant(field.GetDefaultValue());
            var fieldStability = StabilityOf([field.GetCustomAttributes()]).Under(ofType);
            members.Add(new(fieldName, "field", accessibility, isStatic, fieldType, [], [], [],
                $"{accessibility} {(isStatic ? "static " : "")}{modifier}{fieldType} {fieldName}" + (constant is null ? "" : " = " + constant))
            {
                RequiresUnsafe = requiresUnsafe,
                Experimental = fieldStability.Experimental,
                Obsolete = fieldStability.Obsolete,
                ObsoleteIsError = fieldStability.ObsoleteIsError
            });
        }
        return members;
    }

    // Members of an extension grouping type. The grouping type uses compiler-internal type parameter
    // names; each member's marker type carries the block's own type parameters, constraints and receiver.
    private IEnumerable<ApiMember> ExtensionMembers(TypeDefinition grouping, Stability ofType)
    {
        var fallback = new Extension(new Context(Names(grouping.GetGenericParameters()), []), null, []);
        var markers = grouping.GetNestedTypes().Select(reader.GetTypeDefinition)
            .ToDictionary(marker => reader.GetString(marker.Name), StringComparer.Ordinal);
        return Members(grouping, fallback.Context, ofType: ofType, extensionOf: attributes =>
        {
            foreach (var attribute in attributes.Select(reader.GetCustomAttribute))
            {
                if (_names.Method(attribute.Constructor).Type != "System.Runtime.CompilerServices.ExtensionMarkerAttribute") continue;
                if (attribute.DecodeValue(this).FixedArguments is not [{ Value: string markerName }]
                    || !markers.TryGetValue(markerName, out var marker)) return fallback;
                var handle = marker.GetMethods().FirstOrDefault(h => reader.GetString(reader.GetMethodDefinition(h).Name) == "<Extension>$");
                if (handle.IsNil) return fallback;
                var declaration = reader.GetMethodDefinition(handle);
                var context = new Context(Names(marker.GetGenericParameters()), []);
                if (declaration.DecodeSignature(this, context).ParameterTypes is not [var receiverType]) return fallback;
                var receiver = Parameters([receiverType], declaration.GetParameters(), unnamed: "")[0];
                return new Extension(context, receiver, Generics(marker.GetGenericParameters(), context));
            }
            return fallback;
        });
    }

    private static bool IsUnspeakable(TypeDefinition type, MetadataReader metadata)
        => (type.Attributes & TypeAttributes.SpecialName) != 0 && metadata.GetString(type.Name).StartsWith('<');

    private bool IsExtensionGrouping(TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        return IsUnspeakable(type, reader) && HasExtensionAttribute(type.GetCustomAttributes());
    }

    private bool HasExtensionAttribute(CustomAttributeHandleCollection attributes)
        => attributes.Any(h => _names.Method(reader.GetCustomAttribute(h).Constructor).Type == "System.Runtime.CompilerServices.ExtensionAttribute");

    // Grouping (<G>$...) and marker (<M>$...) types are compiler scaffolding for extension blocks.
    private bool IsExtensionScaffolding(TypeDefinitionHandle handle)
    {
        for (var current = handle; !current.IsNil; current = reader.GetTypeDefinition(current).GetDeclaringType())
            if (!reader.GetTypeDefinition(current).GetDeclaringType().IsNil && IsUnspeakable(reader.GetTypeDefinition(current), reader)) return true;
        return false;
    }

    // Under memory-safety rules 2 an unmarked member is safe to call; under older rules nothing is recorded.
    private bool? RequiresUnsafe(IEnumerable<CustomAttributeHandleCollection> attributes)
    {
        if (attributes.SelectMany(collection => collection)
            .Any(handle => _names.Method(reader.GetCustomAttribute(handle).Constructor).Type == RequiresUnsafeAttribute)) return true;
        return _memorySafetyRules >= 2 ? false : null;
    }

    // The compiler takes a [Union] type's cases from the static Create methods of a nested IUnionMembers
    // provider when there is one, otherwise from its public single-parameter constructors.
    private ImmutableArray<string> UnionCases(TypeDefinition type, Context typeContext)
    {
        var providerHandle = type.GetNestedTypes().FirstOrDefault(handle =>
        {
            var nested = reader.GetTypeDefinition(handle);
            return (nested.Attributes & TypeAttributes.Interface) != 0 && reader.StringComparer.Equals(nested.Name, "IUnionMembers");
        });
        IEnumerable<string> parameters;
        if (providerHandle.IsNil)
        {
            // A case passed by reference (an in parameter) is still the value type itself.
            parameters = type.GetMethods().Select(reader.GetMethodDefinition)
                .Where(method => (method.Attributes & (MethodAttributes.MemberAccessMask | MethodAttributes.Static)) == MethodAttributes.Public
                    && reader.StringComparer.Equals(method.Name, ".ctor"))
                .Select(method => method.DecodeSignature(this, typeContext).ParameterTypes)
                .Where(types => types.Length == 1).Select(types => (types[0].Referent ?? types[0]).Text);
        }
        else
        {
            var provider = reader.GetTypeDefinition(providerHandle);
            var context = new Context(Names(provider.GetGenericParameters()), []);
            var union = provider.GetDeclaringType();
            var arity = type.GetGenericParameters().Count;
            parameters = provider.GetMethods().Select(reader.GetMethodDefinition)
                .Where(method => (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public
                    && (method.Attributes & MethodAttributes.Static) != 0 && reader.StringComparer.Equals(method.Name, "Create"))
                .Select(method => UnionFactoryCase(method, union, arity, context)).OfType<string>();
        }
        return parameters.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
    }

    private string? UnionFactoryCase(MethodDefinition method, TypeDefinitionHandle union, int arity, Context context)
    {
        var signature = reader.GetBlobReader(method.Signature);
        if (signature.ReadSignatureHeader().IsGeneric || signature.ReadCompressedInteger() != 1) return null;
        var code = ReadUnmodifiedTypeCode(ref signature);
        if (arity != 0)
        {
            if (code != SignatureTypeCode.GenericTypeInstance) return null;
            code = signature.ReadSignatureTypeCode();
        }
        if (code != SignatureTypeCode.TypeHandle || !IsLocalType(signature.ReadTypeHandle(), union)) return null;
        // An open union returns its own type arguments in order, including any enclosing type's parameters.
        if (arity != 0 && signature.ReadCompressedInteger() != arity) return null;
        for (var index = 0; index < arity; index++)
            if (ReadUnmodifiedTypeCode(ref signature) != SignatureTypeCode.GenericTypeParameter || signature.ReadCompressedInteger() != index) return null;

        var parameterType = signature;
        if (ReadUnmodifiedTypeCode(ref signature) == SignatureTypeCode.ByReference)
        {
            var handle = method.GetParameters().FirstOrDefault(h => reader.GetParameter(h).SequenceNumber == 1);
            if (handle.IsNil || !IsInParameter(reader.GetParameter(handle))) return null;
            parameterType = signature;
        }
        return new SignatureDecoder<SignatureType, Context>(this, reader, context).DecodeType(ref parameterType).Text;
    }

    private bool IsInParameter(Parameter parameter)
    {
        if ((parameter.Attributes & (ParameterAttributes.In | ParameterAttributes.Out)) == ParameterAttributes.Out) return false;
        var attributes = parameter.GetCustomAttributes().Select(h => _names.Method(reader.GetCustomAttribute(h).Constructor).Type)
            .ToHashSet(StringComparer.Ordinal);
        return attributes.Contains("System.Runtime.CompilerServices.IsReadOnlyAttribute")
            && !attributes.Contains(RequiresLocationAttribute);
    }

    private static SignatureTypeCode ReadUnmodifiedTypeCode(ref BlobReader signature)
    {
        var code = signature.ReadSignatureTypeCode();
        while (code is SignatureTypeCode.RequiredModifier or SignatureTypeCode.OptionalModifier)
        {
            signature.ReadTypeHandle();
            code = signature.ReadSignatureTypeCode();
        }
        return code;
    }

    // A return type can name a definition through a TypeRef scoped to this module (ECMA-335 II.22.38).
    private bool IsLocalType(EntityHandle handle, TypeDefinitionHandle definition)
    {
        while (handle.Kind == HandleKind.TypeReference && !definition.IsNil)
        {
            var reference = reader.GetTypeReference((TypeReferenceHandle)handle);
            var type = reader.GetTypeDefinition(definition);
            if (!reader.StringComparer.Equals(reference.Name, reader.GetString(type.Name))
                || !reader.StringComparer.Equals(reference.Namespace, reader.GetString(type.Namespace))) return false;
            handle = reference.ResolutionScope;
            definition = type.GetDeclaringType();
        }
        return definition.IsNil ? handle.Kind == HandleKind.ModuleDefinition && !handle.IsNil : handle == definition;
    }

    private static ImmutableArray<string> Modifiers(TypeDefinition type, string kind, bool closed, bool readOnly, bool byRefLike)
    {
        if (kind == "struct") return [.. readOnly ? new[] { "readonly" } : [], .. byRefLike ? new[] { "ref" } : []];
        if (kind != "class") return [];
        // A closed class is abstract in metadata; C# writes neither abstract nor sealed on it.
        if (closed) return ["closed"];
        var isAbstract = (type.Attributes & TypeAttributes.Abstract) != 0;
        var isSealed = (type.Attributes & TypeAttributes.Sealed) != 0;
        if (isAbstract && isSealed) return ["static"];
        var modifiers = ImmutableArray.CreateBuilder<string>();
        if (isAbstract) modifiers.Add("abstract");
        if (isSealed) modifiers.Add("sealed");
        return modifiers.ToImmutable();
    }

    private ImmutableArray<string>? DerivedTypes(CustomAttribute closed)
    {
        foreach (var argument in closed.DecodeValue(this).NamedArguments)
            if (argument is { Name: "DerivedTypes", Value: ImmutableArray<CustomAttributeTypedArgument<SignatureType>> types })
                return types.Select(item => ((SignatureType)item.Value!).Text).Order(StringComparer.Ordinal).ToImmutableArray();
        return null;
    }

    private string? Layout(TypeDefinition type, string kind, CustomAttribute[] extended)
    {
        if (kind is not ("class" or "struct")) return null;
        return (type.Attributes & TypeAttributes.LayoutMask) switch
        {
            TypeAttributes.AutoLayout => "auto",
            TypeAttributes.SequentialLayout => "sequential",
            TypeAttributes.ExplicitLayout => "explicit",
            // ECMA-335 adds layout value 0x18 for [ExtendedLayout]; the attribute names the kind.
            _ when extended.Length == 1 && extended[0].DecodeValue(this).FixedArguments is [{ Value: int value }] => value switch
            {
                0 => "extended CStruct", 1 => "extended CUnion", _ => "extended kind " + value.ToString(CultureInfo.InvariantCulture)
            },
            _ => "extended"
        };
    }

    private enum Content { Clean, Rejected, Undecided }

    // .NET 11.0.0 refuses to load an extended-layout type (TypeLoadException, observed) when an instance
    // field is a reference, a byref, or a value type with auto layout, directly or nested, or when the
    // type is a ref struct. Fields of value types from other assemblies cannot be decided from here.
    private ImmutableArray<string> ExtendedLayoutNotes(TypeDefinition type, string layout, bool byRefLike)
    {
        var rejection = $"The runtime rejects such a type with {layout} layout when it loads it (TypeLoadException).";
        var notes = ImmutableArray.CreateBuilder<string>();
        if (byRefLike) notes.Add("The type is a ref struct. " + rejection);
        var context = new Context(Names(type.GetGenericParameters()), []);
        foreach (var field in type.GetFields().Select(reader.GetFieldDefinition).Where(f => (f.Attributes & FieldAttributes.Static) == 0))
        {
            var (content, detail) = FieldContent(field, type, []);
            var description = $"Field '{reader.GetString(field.Name)}' ({field.DecodeSignature(this, context)})";
            if (content == Content.Rejected)
                notes.Add($"{description} {detail}. {rejection}");
            else if (content == Content.Undecided)
                notes.Add($"{description}: {detail}, so whether the runtime accepts it with {layout} layout cannot be decided from this assembly's metadata. "
                    + "A reference, a byref or an auto-layout value type inside it makes the type fail to load.");
        }
        return notes.ToImmutable();
    }

    private (Content Content, string Detail) FieldContent(FieldDefinition field, TypeDefinition owner, HashSet<TypeDefinitionHandle> visiting)
    {
        var blob = reader.GetBlobReader(field.Signature);
        if (blob.ReadSignatureHeader().Kind != SignatureKind.Field) throw new BadImageFormatException("Invalid field signature.");
        return TypeContent(ref blob, owner, visiting);
    }

    private (Content Content, string Detail) TypeContent(ref BlobReader blob, TypeDefinition owner, HashSet<TypeDefinitionHandle> visiting)
    {
        var code = blob.ReadByte();
        while (code is 0x1f or 0x20)
        {
            blob.ReadTypeHandle();
            code = blob.ReadByte();
        }
        switch (code)
        {
            // string, class, array, object, single-dimensional array
            case 0x0e or 0x12 or 0x14 or 0x1c or 0x1d:
                return (Content.Rejected, "is a reference type");
            case 0x10:
                return (Content.Rejected, "is a byref");
            // generic instantiation: class or value type, then the generic type and its arguments
            case 0x15:
                if (blob.ReadByte() == 0x12) return (Content.Rejected, "is a reference type");
                var genericHandle = blob.ReadTypeHandle();
                if (genericHandle.Kind != HandleKind.TypeDefinition)
                    return (Content.Undecided, "is a value type defined in another assembly");
                var genericDef = reader.GetTypeDefinition((TypeDefinitionHandle)genericHandle);
                if ((genericDef.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.AutoLayout)
                    return (Content.Rejected, $"is {GetTypeFromDefinition(reader, (TypeDefinitionHandle)genericHandle, 0)}, a value type with auto layout");
                return (Content.Undecided, "is a generic value type whose fields depend on its type arguments");
            case 0x11:
                var handle = blob.ReadTypeHandle();
                if (handle.Kind != HandleKind.TypeDefinition) return (Content.Undecided, "is a value type defined in another assembly");
                var definition = (TypeDefinitionHandle)handle;
                var nested = reader.GetTypeDefinition(definition);
                var nestedName = GetTypeFromDefinition(reader, definition, 0);
                if (nested.BaseType.Kind == HandleKind.TypeReference && Type(nested.BaseType, new([], [])) == "System.Enum")
                    return (Content.Clean, "");
                if ((nested.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.AutoLayout)
                    return (Content.Rejected, $"is {nestedName}, a value type with auto layout");
                if (!visiting.Add(definition)) return (Content.Clean, "");
                var result = (Content.Clean, "");
                foreach (var inner in nested.GetFields().Select(reader.GetFieldDefinition).Where(f => (f.Attributes & FieldAttributes.Static) == 0))
                {
                    var (content, detail) = FieldContent(inner, nested, visiting);
                    var path = $"holds field '{reader.GetString(inner.Name)}' of {nestedName}, which {detail}";
                    if (content == Content.Rejected) return (Content.Rejected, path);
                    if (content == Content.Undecided) result = (Content.Undecided, path);
                }
                return result;
            case 0x13:
                var index = blob.ReadCompressedInteger();
                var parameters = owner.GetGenericParameters();
                var unmanaged = index < parameters.Count && reader.GetGenericParameter(parameters[index]).GetCustomAttributes()
                    .Any(h => _names.Method(reader.GetCustomAttribute(h).Constructor).Type == "System.Runtime.CompilerServices.IsUnmanagedAttribute");
                return unmanaged ? (Content.Clean, "") : (Content.Undecided, "is a type parameter without an unmanaged constraint");
            default:
                return (Content.Clean, "");
        }
    }

    private static ApiMember Member(string name, string kind, IEnumerable<MethodAttributes> attributes, string type,
        IReadOnlyList<DeclaredParameter> parameters, IReadOnlyList<ApiGenericParameter> generics, IReadOnlyList<string> accessors,
        bool? requiresUnsafe, Extension? extension, Stability stability, bool isExtensionMethod = false)
    {
        var flags = attributes.ToArray();
        var accessibility = flags.Any(f => (f & MethodAttributes.MemberAccessMask) == MethodAttributes.Public) ? "public"
            : flags.Any(f => (f & MethodAttributes.MemberAccessMask) == MethodAttributes.FamORAssem) ? "protected-internal" : "protected";
        var isStatic = flags.Any(f => (f & MethodAttributes.Static) != 0);
        var genericText = generics.Count == 0 ? "" : "<" + string.Join(", ", generics.Select(g => g.Name)) + ">";
        var parametersText = (isExtensionMethod ? "this " : "") + string.Join(", ", parameters.Select(p =>
            p.Declaration + (p.Report.DefaultValue is null ? p.Report.Optional ? " [optional]" : "" : " = " + p.Report.DefaultValue)));
        var suffix = kind is "method" or "constructor" ? "(" + parametersText + ")"
            : parameters.Count != 0 ? "[" + parametersText + "]" : "";
        var constraints = string.Concat(generics.Where(g => !g.Constraints.IsEmpty)
            .Select(g => " where " + g.Name + " : " + string.Join(", ", g.Constraints)));
        // A final virtual method (an implicit interface implementation, for example) cannot be overridden.
        var modifiers = flags.Any(f => (f & MethodAttributes.Abstract) != 0) ? "abstract "
            : flags.Any(f => (f & MethodAttributes.Virtual) != 0 && (f & MethodAttributes.Final) == 0) ? "virtual " : "";
        var signature = $"{ExtensionText(extension)}{accessibility} {(isStatic ? "static " : "")}{(requiresUnsafe == true ? "unsafe " : "")}{modifiers}{type} {name}{genericText}{suffix}"
            + (accessors.Count == 0 ? "" : " { " + string.Join("; ", accessors) + "; }") + constraints;
        return new(name, kind, accessibility, isStatic, type, parameters.Select(p => p.Report).ToImmutableArray(), [.. generics], [.. accessors], signature)
        {
            RequiresUnsafe = requiresUnsafe,
            Experimental = stability.Experimental,
            Obsolete = stability.Obsolete,
            ObsoleteIsError = stability.ObsoleteIsError,
            Receiver = extension?.Receiver?.Report,
            ExtensionGenericParameters = extension?.GenericParameters is { Count: > 0 } blockGenerics ? [.. blockGenerics] : null
        };
    }

    // extension<T>(System.Collections.Generic.List`1<T> list) where T : class
    private static string ExtensionText(Extension? extension)
    {
        if (extension is null) return "";
        if (extension.Receiver is not { } receiver) return "extension(receiver not recorded) ";
        var generics = extension.GenericParameters;
        return "extension" + (generics.Count == 0 ? "" : "<" + string.Join(", ", generics.Select(g => g.Name)) + ">")
            + "(" + receiver.Declaration + ")"
            + string.Concat(generics.Where(g => !g.Constraints.IsEmpty).Select(g => " where " + g.Name + " : " + string.Join(", ", g.Constraints))) + " ";
    }

    private IReadOnlyList<DeclaredParameter> Parameters(ImmutableArray<SignatureType> types, ParameterHandleCollection handles, string? unnamed = null)
    {
        var metadata = handles.Select(reader.GetParameter).ToDictionary(p => p.SequenceNumber);
        return types.Select((type, index) =>
        {
            var exists = metadata.TryGetValue(index + 1, out var parameter);
            var flags = exists ? parameter.Attributes : 0;
            var passing = type.Referent is null ? "value" : exists ? ByReferencePassing(parameter) : "ref";
            var name = exists && !parameter.Name.IsNil ? reader.GetString(parameter.Name) : unnamed ?? "arg" + index;
            return new DeclaredParameter(new ApiParameter(name, type.Text, passing, (flags & ParameterAttributes.Optional) != 0,
                exists ? Constant(parameter.GetDefaultValue()) : null), type);
        }).ToArray();
    }

    private string ByReferencePassing(Parameter parameter)
    {
        if ((parameter.Attributes & ParameterAttributes.Out) != 0) return "out";
        if (parameter.GetCustomAttributes().Any(h => _names.Method(reader.GetCustomAttribute(h).Constructor).Type == RequiresLocationAttribute))
            return "ref readonly";
        return (parameter.Attributes & ParameterAttributes.In) != 0 ? "in" : "ref";
    }

    private string[] Names(GenericParameterHandleCollection handles)
        => handles.Select(h => reader.GetString(reader.GetGenericParameter(h).Name)).ToArray();

    private ImmutableArray<ApiGenericParameter> Generics(GenericParameterHandleCollection handles, Context context)
        => handles.Select(handle =>
        {
            var parameter = reader.GetGenericParameter(handle);
            var constraints = ImmutableArray.CreateBuilder<string>();
            if ((parameter.Attributes & GenericParameterAttributes.ReferenceTypeConstraint) != 0) constraints.Add("class");
            if ((parameter.Attributes & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0) constraints.Add("struct");
            constraints.AddRange(parameter.GetConstraints().Select(h => Type(reader.GetGenericParameterConstraint(h).Type, context)));
            if ((parameter.Attributes & GenericParameterAttributes.DefaultConstructorConstraint) != 0) constraints.Add("new()");
            return new ApiGenericParameter(reader.GetString(parameter.Name), constraints.ToImmutable());
        }).ToImmutableArray();

    private void AddAccessor(List<string> result, MethodDefinitionHandle handle, string name, Context context)
    {
        if (handle.IsNil) return;
        var method = reader.GetMethodDefinition(handle);
        if (!Visible(method.Attributes)) return;
        if (name == "set" && method.DecodeSignature(this, context).ReturnType.Text.Contains("System.Runtime.CompilerServices.IsExternalInit", StringComparison.Ordinal)) name = "init";
        result.Add(name + ":" + ((method.Attributes & MethodAttributes.MemberAccessMask) switch
        {
            MethodAttributes.Public => "public", MethodAttributes.Family => "protected", _ => "protected-internal"
        }));
    }

    private string? Constant(ConstantHandle handle)
    {
        if (handle.IsNil) return null;
        var constant = reader.GetConstant(handle);
        var value = reader.GetBlobReader(constant.Value).ReadConstant(constant.TypeCode);
        return value switch
        {
            null => "null", string text => "\"" + Escape(text) + "\"",
            '\'' => @"'\''", char character => "'" + Escape(character.ToString()) + "'",
            bool boolean => boolean ? "true" : "false", _ => Convert.ToString(value, CultureInfo.InvariantCulture)
        };
    }

    private static string Escape(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    private bool Visible(TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var visibility = type.Attributes & TypeAttributes.VisibilityMask;
        return visibility == TypeAttributes.Public || visibility is TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem
            && Visible(type.GetDeclaringType());
    }
    private static bool Visible(MethodAttributes attributes) => (attributes & MethodAttributes.MemberAccessMask)
        is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;

    private string Type(EntityHandle handle, Context context) => handle.Kind switch
    {
        HandleKind.TypeDefinition => GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0).Text,
        HandleKind.TypeReference => GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0).Text,
        HandleKind.TypeSpecification => GetTypeFromSpecification(reader, context, (TypeSpecificationHandle)handle, 0).Text,
        _ => throw new BadImageFormatException("Invalid type signature handle.")
    };

    public SignatureType GetTypeFromDefinition(MetadataReader metadata, TypeDefinitionHandle handle, byte rawTypeKind)
    {
        var type = metadata.GetTypeDefinition(handle);
        return new(type.GetDeclaringType().IsNil ? PeMetadata.Qualified(metadata.GetString(type.Namespace), metadata.GetString(type.Name))
            : GetTypeFromDefinition(metadata, type.GetDeclaringType(), 0).Text + "+" + metadata.GetString(type.Name));
    }
    public SignatureType GetTypeFromReference(MetadataReader metadata, TypeReferenceHandle handle, byte rawTypeKind)
    {
        var type = metadata.GetTypeReference(handle);
        return new(type.ResolutionScope.Kind == HandleKind.TypeReference
            ? GetTypeFromReference(metadata, (TypeReferenceHandle)type.ResolutionScope, 0).Text + "+" + metadata.GetString(type.Name)
            : PeMetadata.Qualified(metadata.GetString(type.Namespace), metadata.GetString(type.Name)));
    }
    public SignatureType GetTypeFromSpecification(MetadataReader metadata, Context context, TypeSpecificationHandle handle, byte rawTypeKind)
        => metadata.GetTypeSpecification(handle).DecodeSignature(this, context);
    public SignatureType GetArrayType(SignatureType elementType, ArrayShape shape)
        => new(elementType.PostfixOperand + "[" + string.Join(",", Enumerable.Range(0, shape.Rank).Select(i =>
            (i < shape.LowerBounds.Length ? shape.LowerBounds[i].ToString(CultureInfo.InvariantCulture) : "") + "..."
            + (i < shape.Sizes.Length ? ((i < shape.LowerBounds.Length ? shape.LowerBounds[i] : 0) + shape.Sizes[i] - 1).ToString(CultureInfo.InvariantCulture) : ""))) + "]");
    public SignatureType GetByReferenceType(SignatureType elementType) => new(elementType.PostfixOperand + "&", elementType);
    public SignatureType GetFunctionPointerType(MethodSignature<SignatureType> signature)
        => new("methodptr[" + signature.Header.CallingConvention + "](" + string.Join(", ", signature.ParameterTypes) + ")->" + signature.ReturnType.Text,
            IsFunctionPointer: true);
    public SignatureType GetGenericInstantiation(SignatureType genericType, ImmutableArray<SignatureType> typeArguments)
        => new(genericType.Text + "<" + string.Join(", ", typeArguments) + ">");
    public SignatureType GetGenericMethodParameter(Context context, int index) => new(index < context.MethodParameters.Length ? context.MethodParameters[index] : "!!" + index);
    public SignatureType GetGenericTypeParameter(Context context, int index) => new(index < context.TypeParameters.Length ? context.TypeParameters[index] : "!" + index);
    public SignatureType GetModifiedType(SignatureType modifier, SignatureType unmodifiedType, bool isRequired)
        => unmodifiedType.Modified((isRequired ? " modreq(" : " modopt(") + modifier.Text + ")");
    public SignatureType GetPinnedType(SignatureType elementType) => new(elementType.PostfixOperand + " pinned");
    public SignatureType GetPointerType(SignatureType elementType) => new(elementType.PostfixOperand + "*");
    public SignatureType GetPrimitiveType(PrimitiveTypeCode typeCode) => new(typeCode switch
    {
        PrimitiveTypeCode.Void => "System.Void", PrimitiveTypeCode.Boolean => "System.Boolean", PrimitiveTypeCode.Char => "System.Char",
        PrimitiveTypeCode.SByte => "System.SByte", PrimitiveTypeCode.Byte => "System.Byte", PrimitiveTypeCode.Int16 => "System.Int16", PrimitiveTypeCode.UInt16 => "System.UInt16",
        PrimitiveTypeCode.Int32 => "System.Int32", PrimitiveTypeCode.UInt32 => "System.UInt32", PrimitiveTypeCode.Int64 => "System.Int64", PrimitiveTypeCode.UInt64 => "System.UInt64",
        PrimitiveTypeCode.Single => "System.Single", PrimitiveTypeCode.Double => "System.Double", PrimitiveTypeCode.String => "System.String", PrimitiveTypeCode.Object => "System.Object",
        PrimitiveTypeCode.IntPtr => "System.IntPtr", PrimitiveTypeCode.UIntPtr => "System.UIntPtr", PrimitiveTypeCode.TypedReference => "System.TypedReference",
        _ => throw new BadImageFormatException("Unknown primitive signature code.")
    });
    public SignatureType GetSZArrayType(SignatureType elementType) => new(elementType.PostfixOperand + "[]");
    public SignatureType GetSystemType() => new("System.Type");
    public bool IsSystemType(SignatureType type) => type.Text == "System.Type";
    public SignatureType GetTypeFromSerializedName(string name) => new(name);
    public PrimitiveTypeCode GetUnderlyingEnumType(SignatureType type) => type.Text == "System.Runtime.InteropServices.ExtendedLayoutKind"
        ? PrimitiveTypeCode.Int32 : throw new BadImageFormatException($"Enum {type} is not decoded in custom attributes.");
}
