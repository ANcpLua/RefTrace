using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using RefTrace.Metadata;

namespace RefTrace.Core;

public static class AssemblyInspector
{
    public static AssemblyReport Read(string path, string? typePattern = null)
    {
        var fullPath = Path.GetFullPath(path);
        using var stream = PeMetadata.Open(fullPath);
        return Read(stream, fullPath, typePattern);
    }

    public static AssemblyReport Read(Stream stream, string sourcePath, string? typePattern = null)
    {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata) throw new InspectionException("unsupported-artifact", "The file has no managed assembly metadata.");
        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly) throw new InspectionException("unsupported-artifact", "The file is a module, not an assembly manifest.");
        var definition = reader.GetAssemblyDefinition();
        var names = new MetadataNames(reader);
        Dictionary<string, string?> attributes = [with(StringComparer.Ordinal)];
        var isReferenceAssembly = false;
        foreach (var handle in definition.GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            var name = names.Method(attribute.Constructor).Type;
            if (name == "System.Runtime.CompilerServices.ReferenceAssemblyAttribute") isReferenceAssembly = true;
            if (name is not ("System.Runtime.Versioning.TargetFrameworkAttribute"
                or "System.Reflection.AssemblyFileVersionAttribute"
                or "System.Reflection.AssemblyInformationalVersionAttribute")) continue;
            var blob = reader.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() != 1) throw new BadImageFormatException("Invalid custom attribute prolog.");
            attributes[name] = blob.ReadSerializedString();
        }

        var references = reader.AssemblyReferences.Select(handle =>
        {
            var reference = reader.GetAssemblyReference(handle);
            return new AssemblyIdentity(reader.GetString(reference.Name), reference.Version.ToString(),
                Text(reader, reference.Culture), Token(reader.GetBlobBytes(reference.PublicKeyOrToken),
                    (reference.Flags & AssemblyFlags.PublicKey) != 0));
        }).OrderBy(r => r.Name, StringComparer.Ordinal).ToImmutableArray();

        ImmutableArray<ApiType> types = typePattern is null ? [] : new ApiSurface(reader).Read(typePattern);

        return new AssemblyReport(sourcePath,
            new(reader.GetString(definition.Name), definition.Version.ToString(), Text(reader, definition.Culture),
                Token(reader.GetBlobBytes(definition.PublicKey), isPublicKey: true)),
            reader.GetGuid(reader.GetModuleDefinition().Mvid).ToString(),
            attributes.GetValueOrDefault("System.Runtime.Versioning.TargetFrameworkAttribute"),
            attributes.GetValueOrDefault("System.Reflection.AssemblyFileVersionAttribute"),
            attributes.GetValueOrDefault("System.Reflection.AssemblyInformationalVersionAttribute"),
            isReferenceAssembly, references, types)
        {
            ForwardedTypes = reader.ExportedTypes.Where(h => IsForwardedType(reader, h))
                .Select(h => ForwardedName(reader, h)).Order(StringComparer.Ordinal).ToImmutableArray(),
            AssemblyMetadata = PeMetadata.AssemblyProperties(reader),
            MemorySafetyRulesVersion = PeMetadata.MemorySafetyRulesVersion(reader),
            DebugDirectoryKinds = pe.ReadDebugDirectory().Select(entry => entry.Type.ToString())
                .Distinct().Order(StringComparer.Ordinal).ToImmutableArray()
        };
    }

    // Per ECMA-335 II.22.14, tdForwarder (IsForwarder) is set only on the outermost ExportedType;
    // nested forwarded types point to their enclosing ExportedType via Implementation.
    private static bool IsForwardedType(MetadataReader reader, ExportedTypeHandle handle)
    {
        var type = reader.GetExportedType(handle);
        if (type.Implementation.Kind != HandleKind.ExportedType) return type.IsForwarder;
        HashSet<ExportedTypeHandle> visited = [handle];
        var current = (ExportedTypeHandle)type.Implementation;
        while (true)
        {
            if (!visited.Add(current)) return false;
            var parent = reader.GetExportedType(current);
            if (parent.Implementation.Kind != HandleKind.ExportedType) return parent.IsForwarder;
            current = (ExportedTypeHandle)parent.Implementation;
        }
    }

    private static string ForwardedName(MetadataReader reader, ExportedTypeHandle handle)
    {
        var type = reader.GetExportedType(handle);
        if (type.Implementation.Kind != HandleKind.ExportedType)
            return PeMetadata.Qualified(reader.GetString(type.Namespace), reader.GetString(type.Name));
        var parts = new List<string> { reader.GetString(type.Name) };
        HashSet<ExportedTypeHandle> visited = [handle];
        var current = (ExportedTypeHandle)type.Implementation;
        while (true)
        {
            if (!visited.Add(current)) throw new BadImageFormatException("Cyclic ExportedType implementation chain.");
            var parent = reader.GetExportedType(current);
            if (parent.Implementation.Kind != HandleKind.ExportedType)
            {
                parts.Add(PeMetadata.Qualified(reader.GetString(parent.Namespace), reader.GetString(parent.Name)));
                break;
            }
            parts.Add(reader.GetString(parent.Name));
            current = (ExportedTypeHandle)parent.Implementation;
        }
        parts.Reverse();
        return string.Join('+', parts);
    }

    private static string? Text(MetadataReader reader, StringHandle handle)
        => handle.IsNil ? null : reader.GetString(handle);

    private static string? Token(byte[] bytes, bool isPublicKey)
    {
        if (bytes.Length == 0) return null;
        // ECMA-335 strong-name tokens use the reversed final eight bytes of SHA-1.
        if (isPublicKey)
        {
            Span<byte> hash = stackalloc byte[20];
            SHA1.HashData(bytes, hash);
            var token = hash[12..];
            token.Reverse();
            return Convert.ToHexStringLower(token);
        }
        return Convert.ToHexStringLower(bytes);
    }
}
