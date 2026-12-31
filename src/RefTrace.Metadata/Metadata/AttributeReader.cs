using System.Collections.Immutable;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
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
        "System.Runtime.CompilerServices.ParamCollectionAttribute",
        "System.Runtime.CompilerServices.PreserveBaseOverridesAttribute",
        "System.Runtime.CompilerServices.ReferenceAssemblyAttribute",
        "System.Runtime.CompilerServices.RequiresLocationAttribute",
        "System.Runtime.Versioning.TargetFrameworkAttribute"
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
        if (typePattern == "*") attributes.Add("assembly", attributes._reader.GetString(attributes._reader.GetAssemblyDefinition().Name), attributes._reader.GetAssemblyDefinition().GetCustomAttributes());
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
            Add("type", name, type.GetCustomAttributes());
            foreach (var property in type.GetProperties().Select(_reader.GetPropertyDefinition)) Add("property", $"{name}.{_reader.GetString(property.Name)}", property.GetCustomAttributes());
            foreach (var @event in type.GetEvents().Select(_reader.GetEventDefinition)) Add("event", $"{name}.{_reader.GetString(@event.Name)}", @event.GetCustomAttributes());
            // The field behind an automatic property has a name in angle brackets.
            foreach (var field in type.GetFields().Select(_reader.GetFieldDefinition).Where(f => !_reader.StringComparer.StartsWith(f.Name, "<")))
                Add("field", $"{name}.{_reader.GetString(field.Name)}", field.GetCustomAttributes());
            foreach (var method in type.GetMethods()) ReadMethod(method);
        }
    }

    private void ReadMethod(MethodDefinitionHandle handle)
    {
        var method = _reader.GetMethodDefinition(handle);
        if (_reader.StringComparer.StartsWith(method.Name, "<") || !CallGraphBuilder.TryResolveMethodId(_reader, _names, _signatures, handle, out var id)) return;
        var name = EffectMethod.WithoutFileHash(id.FullDisplayName);
        Add("method", name, method.GetCustomAttributes());
        foreach (var parameter in method.GetParameters().Select(_reader.GetParameter))
            Add("parameter", $"{name} {(parameter.SequenceNumber == 0 ? "return" : _reader.GetString(parameter.Name))}", parameter.GetCustomAttributes());
    }

    private void Add(string kind, string name, CustomAttributeHandleCollection attributes)
        => _found.TryAdd(new(kind, name), [.. attributes.Select(_reader.GetCustomAttribute).Select(Describe).OfType<AttributeText>()]);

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
            texts.AddRange(value.NamedArguments.Select(a => $"{a.Name} = {Text(new(a.Type, a.Value))}"));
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
