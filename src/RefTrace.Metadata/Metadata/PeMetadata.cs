using System.Collections.Immutable;
using System.IO.Enumeration;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using RefTrace.Core;

namespace RefTrace.Metadata;

internal static class PeMetadata
{
    public static string Qualified(string ns, string name) => ns.Length == 0 ? name : ns + "." + name;

    public static T WithOpenFiles<T>(IReadOnlyList<string> paths, Func<IReadOnlyList<(Stream Stream, string SourcePath)>, T> action)
    {
        if (paths.Count == 0)
            throw new InspectionException("invalid-argument", "Specify at least one managed DLL or EXE.");
        var opened = new List<(Stream Stream, string SourcePath)>(paths.Count);
        try
        {
            foreach (var path in paths)
            {
                var fullPath = Path.GetFullPath(path);
                opened.Add((Open(fullPath), fullPath));
            }
            return action(opened);
        }
        finally
        {
            foreach (var (stream, _) in opened) stream.Dispose();
        }
    }

    // Opening a directory is "access denied" on macOS and Linux, and sends people looking for permissions.
    public static FileStream Open(string path)
        => Directory.Exists(path) ? throw new InspectionException("invalid-argument", "This is a directory. Name the DLL in it.", path) : File.OpenRead(path);

    public static (MetadataReader Reader, MetadataNames Names) OpenMetadata(
        PEReader pe,
        string noMetadataMessage,
        string notAssemblyMessage = "Expected an assembly manifest.")
    {
        if (!pe.HasMetadata)
            throw new InspectionException("unsupported-artifact", noMetadataMessage);
        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly)
            throw new InspectionException("unsupported-artifact", notAssemblyMessage);
        return (reader, new(reader));
    }

    public static string? ReadFirstStringArgument(MetadataReader reader, CustomAttribute attribute, string invalidPrologMessage)
    {
        var blob = reader.GetBlobReader(attribute.Value);
        if (blob.RemainingBytes < 2 || blob.ReadUInt16() != 1)
            throw new BadImageFormatException(invalidPrologMessage);
        return blob.ReadSerializedString();
    }

    public static bool MatchesGlob(string value, string? pattern)
        => pattern is null || FileSystemName.MatchesSimpleExpression(pattern, value, ignoreCase: false);

    public static ImmutableSortedDictionary<string, string?> AssemblyProperties(MetadataReader reader, MetadataNames? names = null)
    {
        names ??= new MetadataNames(reader);
        var values = ImmutableSortedDictionary.CreateBuilder<string, string?>(StringComparer.Ordinal);
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (names.Method(attribute.Constructor).Type != "System.Reflection.AssemblyMetadataAttribute") continue;
            var blob = reader.GetBlobReader(attribute.Value);
            if (blob.RemainingBytes < 2 || blob.ReadUInt16() != 1)
                throw new BadImageFormatException("Invalid assembly metadata attribute prolog.");
            var key = blob.ReadSerializedString();
            var value = blob.ReadSerializedString();
            if (key is not null) values[key] = value;
        }
        return values.ToImmutable();
    }

    // C# 15's updated memory-safety rules record their version on the module (2 for SDK 11.0.100).
    public static int? MemorySafetyRulesVersion(MetadataReader reader, MetadataNames? names = null)
    {
        names ??= new MetadataNames(reader);
        foreach (var handle in reader.GetModuleDefinition().GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (names.Method(attribute.Constructor).Type != "System.Runtime.CompilerServices.MemorySafetyRulesAttribute") continue;
            var blob = reader.GetBlobReader(attribute.Value);
            if (blob.RemainingBytes < 6 || blob.ReadUInt16() != 1)
                throw new BadImageFormatException("Invalid memory-safety rules attribute prolog.");
            return blob.ReadInt32();
        }
        return null;
    }
}
