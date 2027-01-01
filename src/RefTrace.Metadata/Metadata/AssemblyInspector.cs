using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using RefTrace.Core;

namespace RefTrace.Metadata;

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
        ForwardedType[] forwarded = [.. reader.ExportedTypes.Select(handle => Forwarded(reader, handle)).OfType<ForwardedType>().OrderBy(type => type.Name, StringComparer.Ordinal)];

        return new AssemblyReport(sourcePath,
            new(reader.GetString(definition.Name), definition.Version.ToString(), Text(reader, definition.Culture),
                Token(reader.GetBlobBytes(definition.PublicKey), isPublicKey: true)),
            reader.GetGuid(reader.GetModuleDefinition().Mvid).ToString(),
            attributes.GetValueOrDefault("System.Runtime.Versioning.TargetFrameworkAttribute"),
            attributes.GetValueOrDefault("System.Reflection.AssemblyFileVersionAttribute"),
            attributes.GetValueOrDefault("System.Reflection.AssemblyInformationalVersionAttribute"),
            isReferenceAssembly, references, types)
        {
            ForwardedTypes = [.. forwarded.Select(type => type.Name)],
            Forwards = [.. forwarded.Where(type => typePattern is not null && PeMetadata.MatchesType(type.Name, typePattern))],
            AssemblyMetadata = PeMetadata.AssemblyProperties(reader),
            MemorySafetyRulesVersion = PeMetadata.MemorySafetyRulesVersion(reader),
            DebugDirectoryKinds = pe.ReadDebugDirectory().Select(entry => entry.Type.ToString())
                .Distinct().Order(StringComparer.Ordinal).ToImmutableArray()
        };
    }

    // Per ECMA-335 II.22.14 only the outermost type is marked as forwarded and names the assembly; a nested one points to
    // the type around it.
    private static ForwardedType? Forwarded(MetadataReader reader, ExportedTypeHandle handle)
    {
        var type = reader.GetExportedType(handle);
        var name = reader.GetString(type.Name);
        for (var depth = 0; type.Implementation.Kind == HandleKind.ExportedType; depth++)
        {
            if (depth == reader.ExportedTypes.Count) return null;
            type = reader.GetExportedType((ExportedTypeHandle)type.Implementation);
            name = reader.GetString(type.Name) + "+" + name;
        }
        if (!type.IsForwarder || type.Implementation.Kind != HandleKind.AssemblyReference) return null;
        return new(PeMetadata.Qualified(reader.GetString(type.Namespace), name),
            reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)type.Implementation).Name));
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
