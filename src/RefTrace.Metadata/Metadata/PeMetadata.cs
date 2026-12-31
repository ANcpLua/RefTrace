using System.Collections.Immutable;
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
                RequireCode(opened[^1].Stream, fullPath);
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

    // A search for calls finds nothing where there is no code, and that would read as a clean answer.
    public static void RequireCode(Stream stream, string path)
    {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (pe.HasMetadata && pe.GetMetadataReader() is { IsAssembly: true } reader)
        {
            var names = new MetadataNames(reader);
            if (reader.GetAssemblyDefinition().GetCustomAttributes().Any(attribute => names.Method(reader.GetCustomAttribute(attribute).Constructor).Type == "System.Runtime.CompilerServices.ReferenceAssemblyAttribute"))
                throw new InspectionException("unsupported-artifact", "This is a reference assembly: it has signatures and no code. Take the DLL from bin/ or lib/ and not the one from ref/.", path);
        }
        stream.Position = 0;
    }

    // A type by its full metadata name, or by its own name as it stands in the source: Scaffold for Ward.Cli.Scaffold, List
    // for System.Collections.Generic.List`1. A glob is about the full name alone: 'Core*' is no Infrastructure.CoreClient.
    public static bool MatchesType(string name, string? pattern)
    {
        if (MatchesGlob(name, pattern)) return true;
        if (pattern.AsSpan().IndexOfAny(".+*?") >= 0) return false;
        var own = name.AsSpan(name.LastIndexOfAny(['.', '+']) + 1);
        return own.SequenceEqual(pattern) || (own.IndexOf('`') is > 0 and var arity && own[..arity].SequenceEqual(pattern));
    }

    // Exact linear-time glob matcher supporting only '*' and '?' wildcards (so '<', '>', '"' in generic names stay literal).
    public static bool MatchesGlob(string text, string? pattern)
    {
        if (pattern is null) return true;
        var pi = 0;
        var ti = 0;
        var starIndex = -1;
        var matchIndex = 0;

        while (ti < text.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?' || pattern[pi] == text[ti]))
            {
                pi++;
                ti++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                starIndex = pi++;
                matchIndex = ti;
            }
            else if (starIndex >= 0)
            {
                pi = starIndex + 1;
                ti = ++matchIndex;
            }
            else
            {
                return false;
            }
        }

        while (pi < pattern.Length && pattern[pi] == '*')
            pi++;

        return pi == pattern.Length;
    }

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
