using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace RefTrace.Metadata;

// Source lines from the portable PDB beside or inside an assembly.
internal sealed class SourceLocations : IDisposable
{
    private readonly Dictionary<string, MetadataReaderProvider?> _symbols = new(StringComparer.Ordinal);
    private readonly Dictionary<(string AssemblyPath, MethodDefinitionHandle Method), SequencePoint[]> _points = [];
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);

    public void Dispose()
    {
        foreach (var provider in _symbols.Values) provider?.Dispose();
    }

    public SourceLocation? Find(EffectMethod method, int offset)
    {
        if (!method.HasBody) return null;
        if (!_symbols.ContainsKey(method.Assembly.SourcePath)) _symbols[method.Assembly.SourcePath] = Symbols(method.Assembly.Pe, method.Assembly.SourcePath);
        return Find(method.Assembly.SourcePath, method.Handle, offset);
    }

    public SourceLocation? Find(string assemblyPath, MethodDefinitionHandle method, int offset)
    {
        if (!_symbols.TryGetValue(assemblyPath, out var provider)) _symbols[assemblyPath] = provider = Symbols(assemblyPath);
        if (provider is null) return null;
        var reader = provider.GetMetadataReader();
        if (!_points.TryGetValue((assemblyPath, method), out var points))
        {
            try
            {
                points = [.. reader.GetMethodDebugInformation(method).GetSequencePoints().Where(p => !p.IsHidden)];
            }
            catch (BadImageFormatException)
            {
                points = [];
            }
            _points[(assemblyPath, method)] = points;
        }
        if (points.Length == 0) return null;
        var point = Array.FindLast(points, p => p.Offset <= offset);
        if (point.Document.IsNil) point = points[0];
        var file = reader.GetString(reader.GetDocument(point.Document).Name);
        return new(Resolve(file, assemblyPath), point.StartLine, point.StartColumn);
    }

    private static MetadataReaderProvider? Symbols(string assemblyPath)
    {
        if (!File.Exists(assemblyPath)) return null;
        using var pe = new PEReader(File.OpenRead(assemblyPath));
        return Symbols(pe, assemblyPath);
    }

    private static MetadataReaderProvider? Symbols(PEReader pe, string assemblyPath)
    {
        try
        {
            return pe.TryOpenAssociatedPortablePdb(assemblyPath,
                static path => File.Exists(path) ? File.OpenRead(path) : null, out var provider, out _) ? provider : null;
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            // What was found holds without the lines.
            return null;
        }
    }

    // A deterministic build records /_/src/A.cs instead of the checkout's path.
    private string Resolve(string file, string assemblyPath)
    {
        const string root = "/_/";
        if (!file.StartsWith(root, StringComparison.Ordinal)) return file;
        if (_files.TryGetValue(file, out var known)) return known;
        var relative = file[root.Length..];
        if (Path.GetDirectoryName(assemblyPath) is { Length: > 0 } assemblyDir
            && TryWalkUp(assemblyDir, relative) is { } fromAssembly)
            return _files[file] = fromAssembly;
        return _files[file] = TryWalkUp(Environment.CurrentDirectory, relative) ?? file;
    }

    private static string? TryWalkUp(string startDirectory, string relative)
    {
        for (var folder = new DirectoryInfo(startDirectory); folder is not null; folder = folder.Parent)
        {
            var candidate = Path.Combine(folder.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
