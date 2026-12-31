using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace RefTrace.Metadata;

internal readonly record struct AttributeTarget(string Kind, string Name);

internal readonly record struct AttributeText(string Type, string Text);

// The attributes that a person wrote on the assembly, a type, a member or a parameter, as text that a rebuild doesn't
// change.
internal sealed partial class AttributeReader : ICustomAttributeTypeProvider<string>
{
    // What stands for a keyword or tells of the compiler's or a generator's own work. An attribute that nobody here
    // knows is shown: one line too many is seen, a missing one isn't.
    private static readonly HashSet<string> s_notWritten = new(LayersInspector.CompilerAttributes, StringComparer.Ordinal)
    {
        "System.CodeDom.Compiler.GeneratedCodeAttribute",
        // The version, the framework and Debug or Release stand at the head of the report.
        "System.Diagnostics.DebuggableAttribute",
        "System.Reflection.AssemblyConfigurationAttribute",
        "System.Reflection.AssemblyFileVersionAttribute",
        "System.Reflection.AssemblyInformationalVersionAttribute",
        "System.Reflection.DefaultMemberAttribute",
        "System.Runtime.CompilerServices.CompilationRelaxationsAttribute",
        "System.Runtime.CompilerServices.DecimalConstantAttribute",
        "System.Runtime.CompilerServices.ExtensionMarkerAttribute",
        "System.Runtime.CompilerServices.IsClosedTypeAttribute",
        "System.Runtime.CompilerServices.IsUnmanagedAttribute",
        "System.Runtime.CompilerServices.NullablePublicOnlyAttribute",
        "System.Runtime.CompilerServices.ParamCollectionAttribute",
        "System.Runtime.CompilerServices.PreserveBaseOverridesAttribute",
        "System.Runtime.CompilerServices.ReferenceAssemblyAttribute",
        "System.Runtime.CompilerServices.RequiresLocationAttribute",
        "System.Runtime.Versioning.TargetFrameworkAttribute",
        "System.Security.UnverifiableCodeAttribute"
    };

    private readonly MetadataReader _reader;
    private readonly MetadataNames _names;
    private readonly CallGraphBuilder.SignatureProvider _signatures;
    private readonly Dictionary<AttributeTarget, ImmutableArray<AttributeText>> _found = [];
    private Dictionary<string, PrimitiveTypeCode>? _enums;

    private AttributeReader(PEReader pe)
    {
        (_reader, _names) = PeMetadata.OpenMetadata(pe, "An attribute comparison needs a managed assembly.");
        _signatures = new(_names);
    }

    // Every written type, member and parameter, also the ones without an attribute.
    public static Dictionary<AttributeTarget, ImmutableArray<AttributeText>> Read(byte[] bytes, string typePattern)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var pe = new PEReader(stream);
        var attributes = new AttributeReader(pe);
        if (typePattern == "*")
        {
            var (assembly, module) = (attributes._reader.GetAssemblyDefinition(), attributes._reader.GetModuleDefinition());
            attributes.Add("assembly", attributes._reader.GetString(assembly.Name), assembly.GetCustomAttributes());
            attributes.Add("module", attributes._reader.GetString(module.Name), module.GetCustomAttributes());
        }
        attributes.ReadTypes(typePattern);
        return attributes._found;
    }

    private void ReadTypes(string typePattern)
    {
        var stateMachines = MetadataOwners.StateMachineOwners(_reader, _names);
        foreach (var handle in _reader.TypeDefinitions)
        {
            if (!PeMetadata.MatchesGlob(_names.Type(handle), typePattern) || !MetadataOwners.IsWritten(_reader, _names, handle, stateMachines)
                || MetadataOwners.IsFromSourceGenerator(_reader, _names, handle)) continue;
            var type = _reader.GetTypeDefinition(handle);
            var name = EffectMethod.WithoutFileHash(_names.Type(handle));
            Add("type", name, type.GetCustomAttributes(), Switches(type));
            ReadTypeParameters(name, type.GetGenericParameters());
            foreach (var property in type.GetProperties().Select(_reader.GetPropertyDefinition)) Add("property", $"{name}.{_reader.GetString(property.Name)}", property.GetCustomAttributes());
            foreach (var @event in type.GetEvents().Select(_reader.GetEventDefinition)) Add("event", $"{name}.{_reader.GetString(@event.Name)}", @event.GetCustomAttributes());
            // The field behind an automatic property has a name in angle brackets.
            foreach (var field in type.GetFields().Select(_reader.GetFieldDefinition).Where(f => !_reader.StringComparer.StartsWith(f.Name, "<")))
                Add("field", $"{name}.{_reader.GetString(field.Name)}", field.GetCustomAttributes(), Switches(field));
            foreach (var method in type.GetMethods()) ReadMethod(method);
        }
    }

    private void ReadMethod(MethodDefinitionHandle handle)
    {
        var method = _reader.GetMethodDefinition(handle);
        if (_reader.StringComparer.StartsWith(method.Name, "<") || !CallGraphBuilder.TryResolveMethodId(_reader, _names, _signatures, handle, out var id)) return;
        var name = EffectMethod.WithoutFileHash(id.FullDisplayName);
        Add("method", name, method.GetCustomAttributes(), Switches(method));
        ReadTypeParameters(name, method.GetGenericParameters());
        foreach (var parameter in method.GetParameters().Select(_reader.GetParameter))
            Add("parameter", $"{name} {(parameter.SequenceNumber == 0 ? "return" : _reader.GetString(parameter.Name))}", parameter.GetCustomAttributes(),
                Switches(parameter, method.Attributes.HasFlag(MethodAttributes.PinvokeImpl)));
    }

    private void ReadTypeParameters(string owner, GenericParameterHandleCollection parameters)
    {
        foreach (var parameter in parameters.Select(_reader.GetGenericParameter))
            Add("type parameter", $"{owner} {_reader.GetString(parameter.Name)}", parameter.GetCustomAttributes());
    }

    // Two files can each have a `file class` of the same name; their attributes are compared together.
    private void Add(string kind, string name, CustomAttributeHandleCollection attributes, params IEnumerable<AttributeText> switches)
    {
        var target = new AttributeTarget(kind, name);
        _found[target] = [.. _found.GetValueOrDefault(target, []), .. attributes.Select(_reader.GetCustomAttribute).Select(Describe).OfType<AttributeText>(), .. switches];
    }

    // --- Attributes that the compiler turns into flags and tables ------------------------------------------------

    private IEnumerable<AttributeText> Switches(TypeDefinition type)
    {
        var isStruct = !type.BaseType.IsNil && _names.Type(type.BaseType) == "System.ValueType";
        var (kind, characters, layout) = (type.Attributes & TypeAttributes.LayoutMask, type.Attributes & TypeAttributes.StringFormatMask, type.GetLayout());
        // Without the attribute a struct is sequential and a class automatic, and a struct without fields gets one byte.
        var isEmpty = isStruct && layout.Size == 1 && type.GetFields().All(f => _reader.GetFieldDefinition(f).Attributes.HasFlag(FieldAttributes.Static));
        if (kind != (isStruct ? TypeAttributes.SequentialLayout : TypeAttributes.AutoLayout) || characters != TypeAttributes.AnsiClass || layout.PackingSize != 0 || (layout.Size != 0 && !isEmpty))
        {
            yield return Switch("StructLayout", string.Join(", ", new[]
            {
                kind switch { TypeAttributes.AutoLayout => "Auto", TypeAttributes.SequentialLayout => "Sequential", TypeAttributes.ExplicitLayout => "Explicit", _ => kind.ToString() },
                layout.PackingSize == 0 ? null : $"Pack = {layout.PackingSize}", layout.Size == 0 || isEmpty ? null : $"Size = {layout.Size}",
                characters switch { TypeAttributes.AnsiClass => null, TypeAttributes.UnicodeClass => "CharSet = Unicode", _ => "CharSet = Auto" }
            }.OfType<string>()));
        }
        if (((int)type.Attributes & 0x2000) != 0) yield return Switch("Serializable");
        if (type.Attributes.HasFlag(TypeAttributes.Import)) yield return Switch("ComImport");
    }

    private IEnumerable<AttributeText> Switches(FieldDefinition field)
    {
        if (field.GetOffset() >= 0) yield return Switch("FieldOffset", field.GetOffset().ToString(CultureInfo.InvariantCulture));
        if (((int)field.Attributes & 0x80) != 0) yield return Switch("NonSerialized");
        if (!field.GetMarshallingDescriptor().IsNil) yield return Marshalled(field.GetMarshallingDescriptor());
    }

    // runtime-async=on sets its flag on every async method, and MethodBodyReader says so.
    private static IEnumerable<AttributeText> Switches(MethodDefinition method)
        => (method.ImplAttributes & ~(MethodImplAttributes.CodeTypeMask | (MethodImplAttributes)MethodBodyReader.RuntimeAsyncFlag)) is var switches and not 0 ? [Switch("MethodImpl", switches.ToString())] : [];

    private IEnumerable<AttributeText> Switches(Parameter parameter, bool isNative)
    {
        if (!parameter.GetMarshallingDescriptor().IsNil) yield return Marshalled(parameter.GetMarshallingDescriptor());
        // `in` and `out` set the same switches, and only a call into native code copies by them.
        if (isNative && parameter.Attributes.HasFlag(ParameterAttributes.In)) yield return Switch("In");
        if (isNative && parameter.Attributes.HasFlag(ParameterAttributes.Out)) yield return Switch("Out");
    }

    private AttributeText Marshalled(BlobHandle descriptor)
    {
        var bytes = _reader.GetBlobBytes(descriptor);
        return Switch("MarshalAs", $"{(UnmanagedType)bytes[0]}{(bytes.Length == 1 ? "" : ", 0x" + Convert.ToHexStringLower(bytes, 1, bytes.Length - 1))}");
    }

    private static AttributeText Switch(string name, string arguments = "") => new(name, arguments.Length == 0 ? $"[{name}]" : $"[{name}({arguments})]");

    // --- Attributes that stay attributes -------------------------------------------------------------------------

    private AttributeText? Describe(CustomAttribute attribute)
    {
        var type = attribute.Constructor.Kind == HandleKind.MemberReference
                   && _reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent is { Kind: HandleKind.TypeSpecification } generic
            ? _signatures.GetTypeFromSpecification(_reader, null, (TypeSpecificationHandle)generic, 0)
            : _names.Method(attribute.Constructor).Type;
        if (s_notWritten.Contains(type)) return null;
        var arguments = Arguments(attribute);
        var name = type.EndsWith("Attribute", StringComparison.Ordinal) ? type[..^"Attribute".Length] : type;
        return new(type, arguments.Length == 0 ? $"[{name}]" : $"[{name}({arguments})]");
    }

    private string Arguments(CustomAttribute attribute)
    {
        try
        {
            var value = attribute.DecodeValue(this);
            var texts = new List<string>();
            for (var i = 0; i < value.FixedArguments.Length; i++)
            {
                // [TestMethod] and [Fact] take their own place in the source as [CallerFilePath] and [CallerLineNumber],
                // and it moves with every line above.
                if (i + 1 < value.FixedArguments.Length && value.FixedArguments[i].Value is string path && IsSourceFile(path) && value.FixedArguments[i + 1].Value is int)
                {
                    i++;
                    continue;
                }
                texts.Add(Text(value.FixedArguments[i]));
            }
            texts.AddRange(value.NamedArguments.OrderBy(static a => a.Name, StringComparer.Ordinal).Select(a => $"{a.Name} = {Text(new(a.Type, a.Value))}"));
            return string.Join(", ", texts);
        }
        catch (BadImageFormatException)
        {
            // The size of an enum from another assembly is a guess (int), and a wrong one ends here.
            return "0x" + Convert.ToHexStringLower(_reader.GetBlobBytes(attribute.Value));
        }
    }

    private static bool IsSourceFile(string path)
        => (path.StartsWith('/') || (path.Length > 2 && path[1] == ':')) && Path.GetExtension(path) is ".cs" or ".vb" or ".fs" or ".razor" or ".cshtml";

    private static string Text(CustomAttributeTypedArgument<string> argument) => argument.Value switch
    {
        null => "null",
        string text when argument.Type == nameof(PrimitiveTypeCode.String) => $"\"{text.Replace("\\", @"\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"",
        string type => $"typeof({type})",
        ImmutableArray<CustomAttributeTypedArgument<string>> items => $"{{{string.Join(", ", items.Select(Text))}}}",
        var value => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };

    public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
    public string GetSystemType() => "System.Type";
    public bool IsSystemType(string type) => type == "System.Type";
    public string GetSZArrayType(string elementType) => elementType + "[]";
    public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => _names.GetTypeFromDefinition(reader, handle, rawTypeKind);
    public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => _names.GetTypeFromReference(reader, handle, rawTypeKind);
    // typeof(X) names the assembly of X with its version, and a new version of a package is no new attribute.
    public string GetTypeFromSerializedName(string name) => EffectMethod.WithoutFileHash(AssemblyOfType().Replace(name, ""));

    [GeneratedRegex(@", [^,\[\]]+, Version=[^\[\]]*")]
    private static partial Regex AssemblyOfType();

    public PrimitiveTypeCode GetUnderlyingEnumType(string type)
    {
        if (_enums is null)
        {
            _enums = new(StringComparer.Ordinal);
            foreach (var handle in _reader.TypeDefinitions)
                foreach (var field in _reader.GetTypeDefinition(handle).GetFields().Select(_reader.GetFieldDefinition).Where(f => _reader.StringComparer.Equals(f.Name, "value__")))
                    _enums[_names.Type(handle)] = Enum.Parse<PrimitiveTypeCode>(field.DecodeSignature(_names, null));
        }
        return _enums.GetValueOrDefault(type, PrimitiveTypeCode.Int32);
    }
}
