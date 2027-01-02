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
    private const string IsReadOnlyAttribute = "System.Runtime.CompilerServices.IsReadOnlyAttribute";
    private const string IsUnmanagedAttribute = "System.Runtime.CompilerServices.IsUnmanagedAttribute";
    private const string DecimalConstantAttribute = "System.Runtime.CompilerServices.DecimalConstantAttribute";
    private const string ExtensionAttribute = "System.Runtime.CompilerServices.ExtensionAttribute";
    private const string ExtensionMarkerAttribute = "System.Runtime.CompilerServices.ExtensionMarkerAttribute";
    private const string IsClosedTypeAttribute = "System.Runtime.CompilerServices.IsClosedTypeAttribute";
    private const string UnionAttribute = "System.Runtime.CompilerServices.UnionAttribute";
    private const string ExtendedLayoutAttribute = "System.Runtime.InteropServices.ExtendedLayoutAttribute";
    private const string ExperimentalAttribute = "System.Diagnostics.CodeAnalysis.ExperimentalAttribute";
    private const string ObsoleteAttribute = "System.ObsoleteAttribute";
    private const string CompilerFeatureRequiredAttribute = "System.Runtime.CompilerServices.CompilerFeatureRequiredAttribute";

    // What [Experimental] and [Obsolete] say about a symbol. A member inherits what its type says.
    private sealed record Stability(string? Experimental, string? Obsolete, bool? ObsoleteIsError)
    {
        public static readonly Stability None = new(null, null, null);

        public Stability Under(Stability outer) => new(Experimental ?? outer.Experimental,
            Obsolete ?? outer.Obsolete, Obsolete is null ? outer.ObsoleteIsError : ObsoleteIsError);
    }

    private readonly record struct MemberAttributeInfo(
        bool HasRequiresUnsafe,
        bool HasExtension,
        string? ExtensionMarker,
        string? DecimalConstant,
        Stability Stability);

    private readonly record struct TypeAttributeInfo(
        Stability OwnStability,
        CustomAttribute? Closed,
        CustomAttribute? ExtendedLayout,
        int ExtendedLayoutCount,
        bool IsReadOnly,
        bool IsByRefLike,
        bool IsUnion);

    private readonly MetadataNames _names = new(reader);
    private readonly int? _memorySafetyRules = PeMetadata.MemorySafetyRulesVersion(reader);
    private readonly Dictionary<TypeDefinitionHandle, Stability> _stabilityCache = [];

    private static bool IsCompilerGateObsolete(string message, bool? isError)
        => isError == true && message.EndsWith("not supported in this version of your compiler.", StringComparison.Ordinal);

    private Stability DecodeStability(string? experimental, List<CustomAttribute>? obsoletes, bool compilerGate)
    {
        string? obsolete = null;
        bool? error = null;
        if (obsoletes is not null)
        {
            foreach (var attribute in obsoletes)
            {
                var arguments = attribute.DecodeValue(this).FixedArguments;
                var message = arguments is [{ Value: string text }, ..] ? text : "";
                bool? isError = arguments is [_, { Value: true }] ? true : null;
                if (compilerGate && IsCompilerGateObsolete(message, isError)) continue;
                obsolete = message;
                error = isError;
            }
        }
        return experimental is null && obsolete is null ? Stability.None : new(experimental, obsolete, error);
    }

    private TypeAttributeInfo ScanTypeAttributes(CustomAttributeHandleCollection handles)
    {
        string? experimental = null;
        List<CustomAttribute>? obsoletes = null;
        var compilerGate = false;
        CustomAttribute? closed = null;
        CustomAttribute? extendedLayout = null;
        var extendedLayoutCount = 0;
        var isReadOnly = false;
        var isByRefLike = false;
        var isUnion = false;

        foreach (var handle in handles)
        {
            var attribute = reader.GetCustomAttribute(handle);
            switch (_names.Method(attribute.Constructor).Type)
            {
                case ExperimentalAttribute:
                    experimental = attribute.DecodeValue(this).FixedArguments is [{ Value: string id }, ..] ? id : "";
                    break;
                case ObsoleteAttribute:
                    (obsoletes ??= []).Add(attribute);
                    break;
                case CompilerFeatureRequiredAttribute:
                    compilerGate = true;
                    break;
                case IsClosedTypeAttribute:
                    closed ??= attribute;
                    break;
                case ExtendedLayoutAttribute:
                    extendedLayout ??= attribute;
                    extendedLayoutCount++;
                    break;
                case IsReadOnlyAttribute:
                    isReadOnly = true;
                    break;
                case ByRefLikeAttribute:
                    isByRefLike = true;
                    break;
                case UnionAttribute:
                    isUnion = true;
                    break;
            }
        }

        return new(DecodeStability(experimental, obsoletes, compilerGate), closed, extendedLayout, extendedLayoutCount,
            isReadOnly, isByRefLike, isUnion);
    }

    private MemberAttributeInfo ScanMemberAttributes(CustomAttributeHandleCollection handles, bool readMarker, bool readDecimal = false)
    {
        var hasRequiresUnsafe = false;
        var hasExtension = false;
        string? marker = null;
        string? decimalConstant = null;
        string? experimental = null;
        List<CustomAttribute>? obsoletes = null;
        var compilerGate = false;

        foreach (var handle in handles)
        {
            var attribute = reader.GetCustomAttribute(handle);
            switch (_names.Method(attribute.Constructor).Type)
            {
                case RequiresUnsafeAttribute:
                    hasRequiresUnsafe = true;
                    break;
                case ExtensionAttribute:
                    hasExtension = true;
                    break;
                case ExtensionMarkerAttribute when readMarker && marker is null:
                    if (attribute.DecodeValue(this).FixedArguments is [{ Value: string markerName }])
                        marker = markerName;
                    break;
                case DecimalConstantAttribute when readDecimal && decimalConstant is null:
                    decimalConstant = DecodeDecimalConstant(attribute);
                    break;
                case ExperimentalAttribute:
                    experimental = attribute.DecodeValue(this).FixedArguments is [{ Value: string id }, ..] ? id : "";
                    break;
                case ObsoleteAttribute:
                    (obsoletes ??= []).Add(attribute);
                    break;
                case CompilerFeatureRequiredAttribute:
                    compilerGate = true;
                    break;
            }
        }

        return new(hasRequiresUnsafe, hasExtension, marker, decimalConstant, DecodeStability(experimental, obsoletes, compilerGate));
    }

    private string? DecodeDecimalConstant(CustomAttribute attribute)
    {
        var args = attribute.DecodeValue(this).FixedArguments;
        if (args.Length != 5 || args[0].Value is not byte scale || scale > 28 || args[1].Value is not byte sign)
            return null;
        return (args[2].Value, args[3].Value, args[4].Value) switch
        {
            (uint hi, uint mid, uint low) => new decimal(unchecked((int)low), unchecked((int)mid), unchecked((int)hi), sign != 0, scale)
                .ToString(CultureInfo.InvariantCulture),
            (int hi, int mid, int low) => new decimal(low, mid, hi, sign != 0, scale)
                .ToString(CultureInfo.InvariantCulture),
            _ => null
        };
    }

    private Stability StabilityOf(TypeDefinitionHandle handle, Stability? ownStability = null)
    {
        if (_stabilityCache.TryGetValue(handle, out var cached)) return cached;
        var type = reader.GetTypeDefinition(handle);
        var own = ownStability ?? ScanTypeAttributes(type.GetCustomAttributes()).OwnStability;
        var declaring = type.GetDeclaringType();
        var combined = declaring.IsNil ? own : own.Under(StabilityOf(declaring));
        _stabilityCache[handle] = combined;
        return combined;
    }

    public ImmutableArray<ApiType> Read(string pattern)
    {
        var result = new List<ApiType>();
        foreach (var handle in reader.TypeDefinitions)
        {
            if (!Visible(handle) || IsExtensionScaffolding(handle)) continue;
            var name = GetTypeFromDefinition(reader, handle, 0).Text;
            if (!PeMetadata.MatchesType(name, pattern)) continue;
            var type = reader.GetTypeDefinition(handle);
            var context = new Context(Names(type.GetGenericParameters()), []);
            var baseType = type.BaseType.IsNil ? null : Type(type.BaseType, context);
            var attrs = ScanTypeAttributes(type.GetCustomAttributes());
            var stability = StabilityOf(handle, attrs.OwnStability);
            var members = Members(type, context, extensionOf: null, stability);
            // C# 14 extension blocks compile to a nested grouping type whose members carry the declarations.
            foreach (var nested in type.GetNestedTypes().Where(IsExtensionGrouping))
                members.AddRange(ExtensionMembers(reader.GetTypeDefinition(nested), stability));
            var kind = (type.Attributes & TypeAttributes.Interface) != 0 ? "interface" : baseType switch
            {
                "System.Enum" => "enum", "System.ValueType" => "struct", "System.MulticastDelegate" => "delegate", _ => "class"
            };
            var layout = Layout(type, kind, attrs.ExtendedLayout, attrs.ExtendedLayoutCount);
            result.Add(new(name, kind, Generics(type.GetGenericParameters(), context), baseType,
                type.GetInterfaceImplementations().Select(h => Type(reader.GetInterfaceImplementation(h).Interface, context)).Order(StringComparer.Ordinal).ToImmutableArray(),
                members.OrderBy(m => m.Kind, StringComparer.Ordinal).ThenBy(m => m.Signature, StringComparer.Ordinal).ToImmutableArray())
            {
                Modifiers = Modifiers(type, kind, attrs.Closed is not null, attrs.IsReadOnly, attrs.IsByRefLike),
                ClosedDerivedTypes = attrs.Closed is { } closedAttr ? DerivedTypes(closedAttr) : null,
                UnionCases = attrs.IsUnion ? UnionCases(type, context) : null,
                Layout = layout,
                Notes = layout?.StartsWith("extended", StringComparison.Ordinal) == true
                    ? ExtendedLayoutNotes(type, layout, attrs.IsByRefLike) : [],
                Experimental = stability.Experimental,
                Obsolete = stability.Obsolete,
                ObsoleteIsError = stability.ObsoleteIsError
            });
        }
        return result.OrderBy(t => t.Name, StringComparer.Ordinal).ToImmutableArray();
    }

    private List<ApiMember> Members(TypeDefinition type, Context typeContext, Func<string?, Extension>? extensionOf,
        Stability ofType)
    {
        var members = new List<ApiMember>();
        var accessorMethods = new HashSet<MethodDefinitionHandle>();
        var isExtension = extensionOf is not null;
        foreach (var propertyHandle in type.GetProperties())
        {
            var property = reader.GetPropertyDefinition(propertyHandle);
            var accessors = property.GetAccessors();
            var methods = new[] { accessors.Getter, accessors.Setter }.Where(h => !h.IsNil).ToArray();
            accessorMethods.UnionWith(methods);
            var visible = methods.Where(h => Visible(reader.GetMethodDefinition(h).Attributes)).ToArray();
            if (visible.Length == 0) continue;
            var attrs = ScanMemberAttributes(property.GetCustomAttributes(), isExtension);
            var extension = extensionOf?.Invoke(attrs.ExtensionMarker);
            var context = extension?.Context ?? typeContext;
            var signature = property.DecodeSignature(this, context);
            var getter = !accessors.Getter.IsNil ? reader.GetMethodDefinition(accessors.Getter) : default;
            var parameterOwner = !accessors.Getter.IsNil ? getter : reader.GetMethodDefinition(accessors.Setter);
            var parameters = Parameters(signature.ParameterTypes, parameterOwner.GetParameters());
            var descriptions = new List<string>();
            AddAccessor(descriptions, accessors.Getter, "get", context);
            AddAccessor(descriptions, accessors.Setter, "set", context);
            var requiresUnsafe = RequiresUnsafeFlag(attrs.HasRequiresUnsafe || visible.Any(h => HasAttribute(reader.GetMethodDefinition(h).GetCustomAttributes(), RequiresUnsafeAttribute)));
            var returnDisplay = !accessors.Getter.IsNil
                ? ReturnDisplay(signature.ReturnType, getter.GetParameters())
                : ReturnDisplay(signature.ReturnType);
            members.Add(Member(reader.GetString(property.Name), "property", visible.Select(h => reader.GetMethodDefinition(h).Attributes),
                signature.ReturnType.Text, returnDisplay, parameters, [], descriptions,
                requiresUnsafe, extension, attrs.Stability.Under(ofType)));
        }
        foreach (var eventHandle in type.GetEvents())
        {
            var definition = reader.GetEventDefinition(eventHandle);
            var accessors = definition.GetAccessors();
            var methods = new[] { accessors.Adder, accessors.Remover, accessors.Raiser }.Where(h => !h.IsNil).ToArray();
            accessorMethods.UnionWith(methods);
            var visible = methods.Where(h => Visible(reader.GetMethodDefinition(h).Attributes)).ToArray();
            if (visible.Length == 0) continue;
            var attrs = ScanMemberAttributes(definition.GetCustomAttributes(), isExtension);
            var extension = extensionOf?.Invoke(attrs.ExtensionMarker);
            var context = extension?.Context ?? typeContext;
            var descriptions = new List<string>();
            AddAccessor(descriptions, accessors.Adder, "add", context);
            AddAccessor(descriptions, accessors.Remover, "remove", context);
            AddAccessor(descriptions, accessors.Raiser, "raise", context);
            var requiresUnsafe = RequiresUnsafeFlag(attrs.HasRequiresUnsafe || visible.Any(h => HasAttribute(reader.GetMethodDefinition(h).GetCustomAttributes(), RequiresUnsafeAttribute)));
            var eventType = Type(definition.Type, context);
            members.Add(Member(reader.GetString(definition.Name), "event", visible.Select(h => reader.GetMethodDefinition(h).Attributes),
                eventType, eventType, [], [], descriptions,
                requiresUnsafe, extension, attrs.Stability.Under(ofType)));
        }
        foreach (var methodHandle in type.GetMethods())
        {
            var method = reader.GetMethodDefinition(methodHandle);
            if (!Visible(method.Attributes) || accessorMethods.Contains(methodHandle)) continue;
            var nameOfMethod = reader.GetString(method.Name);
            var attrs = ScanMemberAttributes(method.GetCustomAttributes(), isExtension);
            var extension = extensionOf?.Invoke(attrs.ExtensionMarker);
            var methodContext = (extension?.Context ?? typeContext) with { MethodParameters = Names(method.GetGenericParameters()) };
            var signature = method.DecodeSignature(this, methodContext);
            var methodParameters = method.GetParameters();
            var returnDisplay = ReturnDisplay(signature.ReturnType, methodParameters);
            members.Add(Member(nameOfMethod, nameOfMethod is ".ctor" or ".cctor" ? "constructor" : "method", [method.Attributes],
                signature.ReturnType.Text, returnDisplay, Parameters(signature.ParameterTypes, methodParameters),
                Generics(method.GetGenericParameters(), methodContext), [], RequiresUnsafeFlag(attrs.HasRequiresUnsafe),
                extension, attrs.Stability.Under(ofType),
                isExtensionMethod: extension is null && attrs.HasExtension));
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
            var defaultHandle = field.GetDefaultValue();
            var attrs = ScanMemberAttributes(field.GetCustomAttributes(), readMarker: false, readDecimal: defaultHandle.IsNil && isStatic && fieldType == "System.Decimal");
            var requiresUnsafe = RequiresUnsafeFlag(attrs.HasRequiresUnsafe);
            var modifier = (requiresUnsafe == true ? "unsafe " : "") + ((field.Attributes & FieldAttributes.Literal) != 0 ? "const "
                : (field.Attributes & FieldAttributes.InitOnly) != 0 ? "readonly " : "");
            var constant = Constant(reader, defaultHandle) ?? attrs.DecimalConstant;
            var fieldStability = attrs.Stability.Under(ofType);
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
        var markers = new Dictionary<string, TypeDefinition>(StringComparer.Ordinal);
        foreach (var nestedHandle in grouping.GetNestedTypes())
        {
            var marker = reader.GetTypeDefinition(nestedHandle);
            markers.TryAdd(reader.GetString(marker.Name), marker);
        }
        var decoded = new Dictionary<string, Extension>(StringComparer.Ordinal);
        return Members(grouping, fallback.Context, ofType: ofType, extensionOf: markerName =>
        {
            if (markerName is null) return fallback;
            if (decoded.TryGetValue(markerName, out var cached)) return cached;
            if (!markers.TryGetValue(markerName, out var marker)) return fallback;
            var handle = marker.GetMethods().FirstOrDefault(h => reader.GetString(reader.GetMethodDefinition(h).Name) == "<Extension>$");
            if (handle.IsNil) return decoded[markerName] = fallback;
            var declaration = reader.GetMethodDefinition(handle);
            var context = new Context(Names(marker.GetGenericParameters()), []);
            if (declaration.DecodeSignature(this, context).ParameterTypes is not [var receiverType]) return decoded[markerName] = fallback;
            var receiver = Parameters([receiverType], declaration.GetParameters(), unnamed: "")[0];
            return decoded[markerName] = new Extension(context, receiver, Generics(marker.GetGenericParameters(), context));
        });
    }

    private static bool IsUnspeakable(TypeDefinition type, MetadataReader metadata)
        => (type.Attributes & TypeAttributes.SpecialName) != 0 && metadata.GetString(type.Name).StartsWith('<');

    private bool IsExtensionGrouping(TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        return IsUnspeakable(type, reader) && HasAttribute(type.GetCustomAttributes(), ExtensionAttribute);
    }

    private bool HasAttribute(CustomAttributeHandleCollection attributes, string fullName)
    {
        foreach (var handle in attributes)
            if (_names.Method(reader.GetCustomAttribute(handle).Constructor).Type == fullName) return true;
        return false;
    }

    // Grouping (<G>$...) and marker (<M>$...) types are compiler scaffolding for extension blocks.
    private bool IsExtensionScaffolding(TypeDefinitionHandle handle)
    {
        for (var current = handle; !current.IsNil;)
        {
            var definition = reader.GetTypeDefinition(current);
            var declaring = definition.GetDeclaringType();
            if (!declaring.IsNil && IsUnspeakable(definition, reader)) return true;
            current = declaring;
        }
        return false;
    }

    // Under memory-safety rules 2 an unmarked member is safe to call; under older rules nothing is recorded.
    private bool? RequiresUnsafeFlag(bool hasAttribute) => hasAttribute ? true : _memorySafetyRules >= 2 ? false : null;

    private static string ReturnDisplay(SignatureType returnType)
        => returnType.Referent is { } referent ? "ref " + referent.Text : returnType.Text;

    private string ReturnDisplay(SignatureType returnType, ParameterHandleCollection parameters)
    {
        if (returnType.Referent is not { } referent) return returnType.Text;
        var isReadOnly = false;
        foreach (var handle in parameters)
        {
            var parameter = reader.GetParameter(handle);
            if (parameter.SequenceNumber == 0)
            {
                isReadOnly = HasAttribute(parameter.GetCustomAttributes(), IsReadOnlyAttribute);
                break;
            }
        }
        return (isReadOnly ? "ref readonly " : "ref ") + referent.Text;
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
            // A case passed by reference is valid only for an `in` parameter (not `ref`, `out`, or `ref readonly`).
            parameters = type.GetMethods().Select(reader.GetMethodDefinition)
                .Where(method => (method.Attributes & (MethodAttributes.MemberAccessMask | MethodAttributes.Static)) == MethodAttributes.Public
                    && reader.StringComparer.Equals(method.Name, ".ctor"))
                .Select(method => UnionConstructorCase(method, typeContext)).OfType<string>();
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

    private string? UnionConstructorCase(MethodDefinition method, Context typeContext)
    {
        var types = method.DecodeSignature(this, typeContext).ParameterTypes;
        if (types.Length != 1) return null;
        if (types[0].Referent is { } referent)
        {
            var handle = method.GetParameters().FirstOrDefault(h => reader.GetParameter(h).SequenceNumber == 1);
            if (handle.IsNil || !IsInParameter(reader.GetParameter(handle))) return null;
            return referent.Text;
        }
        return types[0].Text;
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

    private bool IsInParameter(Parameter parameter) => ByReferencePassing(parameter) == "in";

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
                return types.Select(static item => item.Value is SignatureType type ? type.Text : null)
                    .OfType<string>()
                    .Order(StringComparer.Ordinal)
                    .ToImmutableArray();
        return null;
    }

    private string? Layout(TypeDefinition type, string kind, CustomAttribute? extended, int extendedCount)
    {
        if (kind is not ("class" or "struct")) return null;
        return (type.Attributes & TypeAttributes.LayoutMask) switch
        {
            TypeAttributes.AutoLayout => "auto",
            TypeAttributes.SequentialLayout => "sequential",
            TypeAttributes.ExplicitLayout => "explicit",
            // ECMA-335 adds layout value 0x18 for [ExtendedLayout]; the attribute names the kind.
            _ when extendedCount == 1 && extended is { } attr && attr.DecodeValue(this).FixedArguments is [{ Value: int value }] => value switch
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
            case 0x16:
                return (Content.Rejected, "is a TypedReference (byref-like)");
            // generic instantiation: class or value type, then the generic type and its arguments
            case 0x15:
                if (blob.ReadByte() == 0x12) return (Content.Rejected, "is a reference type");
                var genericHandle = blob.ReadTypeHandle();
                if (genericHandle.Kind != HandleKind.TypeDefinition)
                    return (Content.Undecided, "is a value type defined in another assembly");
                var genericDefinition = (TypeDefinitionHandle)genericHandle;
                var genericDef = reader.GetTypeDefinition(genericDefinition);
                var genericName = GetTypeFromDefinition(reader, genericDefinition, 0);
                if (HasAttribute(genericDef.GetCustomAttributes(), ByRefLikeAttribute))
                    return (Content.Rejected, $"is {genericName}, a ref struct");
                if ((genericDef.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.AutoLayout)
                    return (Content.Rejected, $"is {genericName}, a value type with auto layout");
                if (visiting.Add(genericDefinition))
                {
                    try
                    {
                        foreach (var inner in genericDef.GetFields().Select(reader.GetFieldDefinition).Where(f => (f.Attributes & FieldAttributes.Static) == 0))
                        {
                            var (content, detail) = FieldContent(inner, genericDef, visiting);
                            if (content == Content.Rejected)
                                return (Content.Rejected, $"holds field '{reader.GetString(inner.Name)}' of {genericName}, which {detail}");
                        }
                    }
                    finally
                    {
                        visiting.Remove(genericDefinition);
                    }
                }
                return (Content.Undecided, "is a generic value type whose fields depend on its type arguments");
            case 0x11:
                var handle = blob.ReadTypeHandle();
                if (handle.Kind != HandleKind.TypeDefinition) return (Content.Undecided, "is a value type defined in another assembly");
                var definition = (TypeDefinitionHandle)handle;
                var nested = reader.GetTypeDefinition(definition);
                var nestedName = GetTypeFromDefinition(reader, definition, 0);
                if (!nested.BaseType.IsNil && Type(nested.BaseType, new([], [])) == "System.Enum")
                    return (Content.Clean, "");
                if (HasAttribute(nested.GetCustomAttributes(), ByRefLikeAttribute))
                    return (Content.Rejected, $"is {nestedName}, a ref struct");
                if ((nested.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.AutoLayout)
                    return (Content.Rejected, $"is {nestedName}, a value type with auto layout");
                if (!visiting.Add(definition)) return (Content.Clean, "");
                try
                {
                    var result = (Content.Clean, "");
                    foreach (var inner in nested.GetFields().Select(reader.GetFieldDefinition).Where(f => (f.Attributes & FieldAttributes.Static) == 0))
                    {
                        var (content, detail) = FieldContent(inner, nested, visiting);
                        var path = $"holds field '{reader.GetString(inner.Name)}' of {nestedName}, which {detail}";
                        if (content == Content.Rejected) return (Content.Rejected, path);
                        if (content == Content.Undecided) result = (Content.Undecided, path);
                    }
                    return result;
                }
                finally
                {
                    visiting.Remove(definition);
                }
            case 0x13:
                var index = blob.ReadCompressedInteger();
                var parameters = owner.GetGenericParameters();
                if (index < parameters.Count)
                {
                    var parameter = reader.GetGenericParameter(parameters[index]);
                    if ((parameter.Attributes & GenericParameterAttributes.ReferenceTypeConstraint) != 0)
                        return (Content.Rejected, "is a reference-constrained type parameter");
                    if (HasAttribute(parameter.GetCustomAttributes(), IsUnmanagedAttribute))
                        return (Content.Clean, "");
                }
                return (Content.Undecided, "is a type parameter without an unmanaged constraint");
            default:
                return (Content.Clean, "");
        }
    }

    private static ApiMember Member(string name, string kind, IEnumerable<MethodAttributes> attributes, string type, string returnDisplay,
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
        var signature = $"{ExtensionText(extension)}{accessibility} {(isStatic ? "static " : "")}{(requiresUnsafe == true ? "unsafe " : "")}{modifiers}{returnDisplay} {name}{genericText}{suffix}"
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
        if (types.IsEmpty) return [];
        var handlesByIndex = new ParameterHandle[types.Length];
        foreach (var handle in handles)
        {
            var seq = reader.GetParameter(handle).SequenceNumber;
            if (seq >= 1 && seq <= types.Length && handlesByIndex[seq - 1].IsNil)
                handlesByIndex[seq - 1] = handle;
        }
        var result = new DeclaredParameter[types.Length];
        for (var index = 0; index < types.Length; index++)
        {
            var type = types[index];
            var handle = handlesByIndex[index];
            var exists = !handle.IsNil;
            var parameter = exists ? reader.GetParameter(handle) : default;
            var flags = exists ? parameter.Attributes : 0;
            var passing = type.Referent is null ? "value" : exists ? ByReferencePassing(parameter) : "ref";
            var name = exists && !parameter.Name.IsNil ? reader.GetString(parameter.Name) : unnamed ?? "arg" + index;
            var optional = (flags & ParameterAttributes.Optional) != 0;
            string? defaultValue = null;
            if (exists)
            {
                defaultValue = Constant(reader, parameter.GetDefaultValue());
                if (defaultValue is null && optional && type.Text == "System.Decimal")
                    defaultValue = DecimalConstantOf(parameter.GetCustomAttributes());
            }
            result[index] = new DeclaredParameter(new ApiParameter(name, type.Text, passing, optional, defaultValue), type);
        }
        return result;
    }

    private string? DecimalConstantOf(CustomAttributeHandleCollection handles)
    {
        foreach (var handle in handles)
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (_names.Method(attribute.Constructor).Type == DecimalConstantAttribute)
                return DecodeDecimalConstant(attribute);
        }
        return null;
    }

    private string ByReferencePassing(Parameter parameter)
    {
        var direction = parameter.Attributes & (ParameterAttributes.In | ParameterAttributes.Out);
        if (direction == ParameterAttributes.Out) return "out";
        var isReadOnly = false;
        foreach (var handle in parameter.GetCustomAttributes())
        {
            var attributeType = _names.Method(reader.GetCustomAttribute(handle).Constructor).Type;
            if (attributeType == RequiresLocationAttribute) return "ref readonly";
            if (attributeType == IsReadOnlyAttribute) isReadOnly = true;
        }
        return isReadOnly ? "in" : "ref";
    }

    private string[] Names(GenericParameterHandleCollection handles)
        => handles.Select(h => reader.GetString(reader.GetGenericParameter(h).Name)).ToArray();

    private ImmutableArray<ApiGenericParameter> Generics(GenericParameterHandleCollection handles, Context context)
        => handles.Select(handle =>
        {
            var parameter = reader.GetGenericParameter(handle);
            var constraints = ImmutableArray.CreateBuilder<string>();
            if ((parameter.Attributes & GenericParameterAttributes.ReferenceTypeConstraint) != 0) constraints.Add("class");
            if (HasAttribute(parameter.GetCustomAttributes(), IsUnmanagedAttribute)) constraints.Add("unmanaged");
            else if ((parameter.Attributes & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0) constraints.Add("struct");
            constraints.AddRange(parameter.GetConstraints().Select(h => Type(reader.GetGenericParameterConstraint(h).Type, context)));
            if ((parameter.Attributes & GenericParameterAttributes.DefaultConstructorConstraint) != 0) constraints.Add("new()");
            if ((parameter.Attributes & GenericParameterAttributes.AllowByRefLike) != 0) constraints.Add("allows ref struct");
            return new ApiGenericParameter(reader.GetString(parameter.Name), constraints.ToImmutable())
            {
                Variance = (parameter.Attributes & GenericParameterAttributes.VarianceMask) switch
                {
                    GenericParameterAttributes.Covariant => "out",
                    GenericParameterAttributes.Contravariant => "in",
                    _ => null
                }
            };
        }).ToImmutableArray();

    private void AddAccessor(List<string> result, MethodDefinitionHandle handle, string name, Context context)
    {
        if (handle.IsNil) return;
        var method = reader.GetMethodDefinition(handle);
        if (!Visible(method.Attributes)) return;
        if (name == "set" && method.DecodeSignature(this, context).ReturnType.Text
            .Contains(" modreq(System.Runtime.CompilerServices.IsExternalInit)", StringComparison.Ordinal)) name = "init";
        result.Add(name + ":" + ((method.Attributes & MethodAttributes.MemberAccessMask) switch
        {
            MethodAttributes.Public => "public", MethodAttributes.Family => "protected", _ => "protected-internal"
        }));
    }

    internal static string? Constant(MetadataReader reader, ConstantHandle handle)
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
        var current = handle;
        HashSet<TypeDefinitionHandle>? visited = null;
        var depth = 0;
        while (!current.IsNil)
        {
            var type = reader.GetTypeDefinition(current);
            var visibility = type.Attributes & TypeAttributes.VisibilityMask;
            if (visibility == TypeAttributes.Public) return true;
            if (visibility is not (TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem))
                return false;
            var declaring = type.GetDeclaringType();
            if (++depth > 8)
            {
                visited ??= [handle];
                if (!visited.Add(declaring)) return false;
            }
            current = declaring;
        }
        return false;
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
