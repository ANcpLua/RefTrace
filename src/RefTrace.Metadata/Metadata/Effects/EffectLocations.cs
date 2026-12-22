using System.Reflection.Metadata;

namespace RefTrace.Metadata;

// Source lines from the portable PDB beside or inside an assembly.
internal sealed class EffectLocations : IDisposable
{
    private readonly Dictionary<EffectAssembly, MetadataReaderProvider?> _symbols = [];
    private readonly Dictionary<EffectMethod, SequencePoint[]> _points = [];
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);

    public void Dispose()
    {
        foreach (var provider in _symbols.Values) provider?.Dispose();
    }

    public SourceLocation? Find(EffectMethod method, int offset)
    {
        if (!method.HasBody || Symbols(method.Assembly) is not { } provider) return null;
        var reader = provider.GetMetadataReader();
        if (!_points.TryGetValue(method, out var points))
        {
            _points[method] = points = [.. reader.GetMethodDebugInformation(method.Handle).GetSequencePoints().Where(p => !p.IsHidden)];
        }
        if (points.Length == 0) return null;
        var point = Array.FindLast(points, p => p.Offset <= offset);
        if (point.Document.IsNil) point = points[0];
        var file = reader.GetString(reader.GetDocument(point.Document).Name);
        return new(Resolve(file), point.StartLine, point.StartColumn);
    }

    private MetadataReaderProvider? Symbols(EffectAssembly assembly)
    {
        if (_symbols.TryGetValue(assembly, out var known)) return known;
        try
        {
            return _symbols[assembly] = assembly.Pe.TryOpenAssociatedPortablePdb(assembly.SourcePath,
                path => File.Exists(path) ? File.OpenRead(path) : null, out var provider, out _) ? provider : null;
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            // The effects hold without the lines.
            return _symbols[assembly] = null;
        }
    }

    // A deterministic build records /_/src/A.cs instead of the checkout's path.
    private string Resolve(string file)
    {
        const string root = "/_/";
        if (!file.StartsWith(root, StringComparison.Ordinal)) return file;
        if (_files.TryGetValue(file, out var known)) return known;
        for (var folder = new DirectoryInfo(Environment.CurrentDirectory); folder is not null; folder = folder.Parent)
        {
            var candidate = Path.Combine(folder.FullName, file[root.Length..]);
            if (File.Exists(candidate)) return _files[file] = candidate;
        }
        return _files[file] = file;
    }
}
