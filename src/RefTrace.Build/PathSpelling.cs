namespace RefTrace.Build;

public static class PathSpelling
{
    // The path as the disk spells it: links resolved, and each name in its stored upper and lower case.
    // A build started under another spelling of its folder can ignore .editorconfig sections (one bug, filed as
    // dotnet/msbuild#15801 and dotnet/roslyn#85538; measured with SDK 11.0.101 on 2026-12-09), so a gate could pass
    // on one machine and fail on another. SymlinkEditorConfigControlTests turns red when the SDK that global.json
    // pins no longer has the bug. Names that do not exist are kept as given.
    private const int MaxLinkDepth = 64;

    public static string RealPath(string path) => RealPath(path, depth: 0);

    private static string RealPath(string path, int depth)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        if (root.Length >= 2 && root[1] == ':' && char.IsAsciiLetterLower(root[0]))
            root = char.ToUpperInvariant(root[0]) + root[1..];
        if (depth >= MaxLinkDepth) return root + full[root.Length..];
        var current = root;
        foreach (var name in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, StoredName(current, name));
            current = ResolveLink(next, depth);
        }
        return current;
    }

    private static string ResolveLink(string path, int depth)
    {
        try
        {
            FileSystemInfo entry = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (entry.LinkTarget is null) return path;
            if (entry.ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                var targetFull = target.FullName;
                if (string.Equals(targetFull, path, SolutionFolder.PathComparison)) return path;
                return RealPath(targetFull, depth + 1);
            }
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return path;
        }
    }

    private static string StoredName(string directory, string name)
    {
        try
        {
            string? other = null;
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var stored = Path.GetFileName(entry);
                if (string.Equals(stored, name, StringComparison.Ordinal)) return name;
                if (string.Equals(stored, name, StringComparison.OrdinalIgnoreCase)) other ??= stored;
            }
            // Another case is the same entry only on a file system that ignores case.
            return other is not null && Path.Exists(Path.Combine(directory, name)) ? other : name;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return name; }
    }
}
