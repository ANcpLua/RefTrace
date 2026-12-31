using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using RefTrace.Core;

namespace RefTrace.Build;

// Environment adds to the variables the process inherits; a null value removes one.
public sealed record ProcessRequest(string Executable, IReadOnlyList<string> Arguments, string Directory,
    TimeSpan Timeout, IReadOnlyDictionary<string, string?> Environment);

// What `warnings`, `outdated` and `cleanup` take from the machine. Tests replace the processes, the cache,
// the Rider installation, the clock and the .NET release index.
public sealed record MachineHost
{
    public Func<ProcessRequest, CancellationToken, Task<ProcessResult>> Run { get; init; } = (request, token) =>
        ProcessCapture.RunAsync(request.Executable, request.Arguments, request.Directory, request.Timeout, token, request.Environment);
    // Rider's caches stay here between runs; each run's build goes to a folder below it that the run deletes.
    public string CacheDirectory { get; init; } = DefaultCacheDirectory();
    public IReadOnlyList<string> RiderApps { get; init; } = InspectCodeNotes.DefaultRiderApps();
    public string CurrentDirectory { get; init; } = Directory.GetCurrentDirectory();
    // What `warnings` reads its wall times from.
    public TimeProvider Time { get; init; } = TimeProvider.System;
    // Where progress lines (such as waiting on a shared cache lock) go; null uses the CLI error writer or stderr.
    public TextWriter? Progress { get; init; }
    // How long `warnings` waits for another run to release the shared jb cache lock; null uses RuleInputs.DefaultCacheLockTimeout.
    public TimeSpan? CacheLockTimeout { get; init; }
    // The JSON document that lists the newest SDK of every .NET release channel.
    public Func<CancellationToken, Task<string>> SdkReleaseIndex { get; init; } = DotNetReleases.DownloadIndexAsync;
    // The answer of an issue tracker's API, for `suppressions --online`.
    public Func<Uri, CancellationToken, Task<string>> IssueApi { get; init; } = IssueTrackers.DownloadAsync;

    // REFTRACE_CACHE names the folder, for a CI job that keeps it between runs; else the user's cache folder.
    private static string DefaultCacheDirectory()
    {
        if (Environment.GetEnvironmentVariable("REFTRACE_CACHE") is { Length: not 0 } folder) return Path.GetFullPath(folder);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Caches", "RefTrace");
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RefTrace", "Cache");
        return Path.Combine(Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: not 0 } cache ? cache : Path.Combine(home, ".cache"), "RefTrace");
    }
}

// A local tool as `dotnet tool list --local` resolves it for a folder.
public sealed record LocalTool(string PackageId, string Version, string Manifest)
{
    public IReadOnlyList<string> Commands { get; init; } = [];
}

// What the three commands read from a solution's folder in the same way.
internal static class SolutionFolder
{
    internal static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    internal static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    internal static readonly HashSet<string> SkippedDirectories =
        [with(StringComparer.OrdinalIgnoreCase), ".git", ".vs", ".idea", ".venv", "node_modules", "bin", "obj", "artifacts"];

    // A project that treats warnings as errors stops its build at the first project with a warning, and the
    // projects that reference it are never compiled: their findings would be missing. Given as global
    // properties, these leave every warning a warning. Each one answers another way of asking for errors, and
    // SDK 11.0.101 needs all five (measured on 2026-12-10, docs/REFERENCE.md): the first three reach the compiler
    // and jb, the last two MSBuild's own log. A rule that a rule file sets to `error` is no warning and stays an error.
    internal static readonly string[] WarningsStayWarningsProperties =
    [
        "TreatWarningsAsErrors=false", "WarningsAsErrors=", "CodeAnalysisTreatWarningsAsErrors=false",
        "MSBuildTreatWarningsAsErrors=false", "MSBuildWarningsAsErrors="
    ];
    internal static readonly string[] WarningsStayWarningsArgs =
        [.. WarningsStayWarningsProperties.Select(property => "-p:" + property)];

    // The team-shared layers (solution and project .DotSettings) count; what one machine saved does not.
    internal static readonly IReadOnlyList<string> DisabledSettingsLayers =
        ["GlobalAll", "GlobalPerProduct", "SolutionPersonal", "ProjectPersonal"];

    // English messages, so every machine reports the same text for one commit. MSBuild reads PWD. No
    // DOTNET_ROLL_FORWARD reaches the engines: Fallout's command line starts a build with it set to Major, every
    // process below inherits it, and on a GitHub runner that also had the .NET 8 and 9 runtimes jb 2026.3.1 then
    // failed at startup with exit 134, unable to load System.Runtime 10.0.0.0 (Paperless, 2026-12-11).
    internal static Dictionary<string, string?> Environment(string root) => new(StringComparer.Ordinal)
    {
        ["DOTNET_CLI_UI_LANGUAGE"] = "en", ["DOTNET_NOLOGO"] = "1", ["PWD"] = root, ["DOTNET_ROLL_FORWARD"] = null
    };

    internal static IReadOnlyList<string> LocalToolsCommand => ["tool", "list", "--local", "--format", "json"];

    // The answer of `dotnet tool list --local --format json`; null when it is none.
    internal static IReadOnlyList<LocalTool>? LocalTools(ProcessResult listing)
    {
        try
        {
            using var document = JsonDocument.Parse(listing.Output);
            if (listing.ExitCode != 0 || document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("data", out var tools) || tools.ValueKind != JsonValueKind.Array)
                return null;
            List<LocalTool> found = [];
            foreach (var tool in tools.EnumerateArray())
                if (Text(tool, "packageId") is { } id && Text(tool, "version") is { } version && Text(tool, "manifest") is { } manifest)
                    found.Add(new(id, version, manifest)
                    {
                        Commands = tool.TryGetProperty("commands", out var commands) && commands.ValueKind == JsonValueKind.Array
                            ? [.. commands.EnumerateArray().Where(command => command.ValueKind == JsonValueKind.String).Select(command => command.GetString()!)] : []
                    });
            return found;
        }
        catch (JsonException) { return null; }
    }

    // The answer of `dotnet tool list --global --format json`; empty when it is none.
    internal static IReadOnlyList<(string PackageId, string Version)> GlobalTools(ProcessResult listing)
    {
        try
        {
            using var document = JsonDocument.Parse(listing.Output);
            if (listing.ExitCode == 0 && document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("data", out var tools) && tools.ValueKind == JsonValueKind.Array)
                return tools.EnumerateArray().Where(tool => Text(tool, "packageId") is not null && Text(tool, "version") is not null)
                    .Select(tool => (Text(tool, "packageId")!, Text(tool, "version")!)).ToArray();
        }
        catch (JsonException) { }
        return [];
    }

    // The jb that dotnet resolves for this folder.
    internal static LocalTool? PinnedJb(ProcessResult listing, string root)
        => (LocalTools(listing) ?? throw new InspectionException("sdk-unavailable",
                "dotnet could not list the local tools of this folder: " + FirstLines(listing), root))
            .FirstOrDefault(tool => string.Equals(tool.PackageId, InspectCodeNotes.ToolPackage, StringComparison.OrdinalIgnoreCase));

    // The global.json the SDK uses for root, the first one up the folders; null when there is none.
    internal static string? GlobalJsonPath(string root)
    {
        for (var folder = root; folder is not null; folder = Path.GetDirectoryName(folder))
            if (File.Exists(Path.Combine(folder, "global.json"))) return Path.Combine(folder, "global.json");
        return null;
    }

    // global.json and tool manifests; the SDK accepts comments and trailing commas in them.
    internal static JsonDocument ReadJson(string path) => JsonDocument.Parse(File.ReadAllText(path),
        new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

    // The global.json the SDK uses for root, as the report names it, and the SDK version it pins.
    internal static (string? Path, string? Version) GlobalJson(string root)
    {
        if (GlobalJsonPath(root) is not { } path) return (null, null);
        try
        {
            using var document = ReadJson(path);
            return (Shown(path, root), document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("sdk", out var sdk) ? Text(sdk, "version") : null);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { return (Shown(path, root), null); }
    }

    internal static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    internal static JsonElement? Child(JsonElement? element, string name)
        => element is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var child) ? child : null;

    internal static JsonElement[] Items(JsonElement? element)
        => element is { ValueKind: JsonValueKind.Array } value ? [.. value.EnumerateArray()] : [];

    // MSBuild splits -p:Name=Value switches at commas and semicolons, which a folder's name can have
    // (MSB1006, measured with SDK 11.0.101 on 2026-12-10).
    internal static string EscapeMsBuildProperty(string text)
        => text.Replace("%", "%25", StringComparison.Ordinal)
            .Replace(";", "%3B", StringComparison.Ordinal)
            .Replace(",", "%2C", StringComparison.Ordinal);

    // The folder of the Git repository holding root, or null when root is outside Git.
    internal static string? FindRepositoryRoot(string root)
    {
        for (var folder = root; folder is not null; folder = Path.GetDirectoryName(folder))
            if (Path.Exists(Path.Combine(folder, ".git"))) return folder;
        return null;
    }

    internal static XDocument LoadXml(Stream stream, LoadOptions options = LoadOptions.None)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader, options);
    }

    internal static XDocument LoadXml(string path, LoadOptions options = LoadOptions.None)
    {
        // From a stream: XmlReader reads a path as a URI, in which # and % have a meaning of their own.
        using var stream = File.OpenRead(path);
        return LoadXml(stream, options);
    }

    internal static XDocument? TryLoadXml(string path, LoadOptions options = LoadOptions.None)
    {
        try { return LoadXml(path, options); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException) { return null; }
    }

    // A path as the report names it: relative to the solution folder, with .. for a parent folder.
    internal static string Shown(string path, string root) => Path.GetRelativePath(root, path).Replace('\\', '/');

    // The name of a file given on the command line, relative to the solution folder.
    // A relative path resolves against the current directory first, then falls back to the solution folder.
    internal static string NamedFile(string file, string currentDirectory, string root, string option)
    {
        var path = PathSpelling.RealPath(Path.GetFullPath(file, currentDirectory));
        if (!Path.IsPathRooted(file) && (!File.Exists(path) || !IsWithin(path, root)))
        {
            var fromRoot = PathSpelling.RealPath(Path.GetFullPath(file, root));
            if (IsWithin(fromRoot, root)
                && (File.Exists(fromRoot) || ((!Directory.Exists(path) || !IsWithin(path, root)) && Directory.Exists(fromRoot))))
                path = fromRoot;
        }
        if (Directory.Exists(path))
            throw new InspectionException("invalid-argument", $"A path named with {option} is a directory, not a file.", path);
        if (!File.Exists(path))
            throw new InspectionException("file-not-found", $"A file named with {option} does not exist.", path);
        var relative = Path.GetRelativePath(root, path);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new InspectionException("invalid-argument", $"A file named with {option} lies outside {root}, the solution's folder.", path);
        return relative.Replace('\\', '/');
    }

    // A root that ends with a separator is that of a drive or of the file system.
    internal static bool IsWithin(string folder, string root)
        => folder.Length >= root.Length && folder.StartsWith(root, PathComparison)
            && (folder.Length == root.Length || root.EndsWith(Path.DirectorySeparatorChar) || folder[root.Length] == Path.DirectorySeparatorChar);

    internal static bool IsSolution(string path) => Path.GetExtension(path).ToLowerInvariant() is ".slnx" or ".sln";
    internal static bool IsProject(string path) => Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj";

    internal static string FirstLines(ProcessResult result)
        => string.Join(" / ", (result.Output + "\n" + result.Error).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(5).Select(line => string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries))));

    internal static string LastLines(string text, int count)
        => string.Join('\n', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd()).TakeLast(count));
}
