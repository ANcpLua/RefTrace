using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RefTrace.Core;

namespace RefTrace.Build;

// Key is one value for one state of the rule inputs: every changed, added or removed file gives another one.
// Projects are the project files that were evaluated, and NoWarn what their NoWarn keeps out of both engines.
public sealed record RuleInputState(string Key, IReadOnlyList<string> Projects, IReadOnlyList<NoWarnId> NoWarn);

// The files that decide what the engines report for a solution. jb keeps the results of Roslyn analyzers in
// its cache and does not notice when a rule changes: with jb 2026.3.1 a CA rule set to `none` in .editorconfig,
// or named in a project's NoWarn, was still reported from the cache, and an empty cache reported nothing
// (measured on 2026-12-10). So `ref warnings` gives jb a cache that belongs to one state of these files.
public static partial class RuleInputs
{
    // In a parent folder only the files that MSBuild and the engines look up by name count.
    private static readonly string[] InheritedFiles =
        [".editorconfig", ".globalconfig", "global.json", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"];

    public static async Task<RuleInputState> ReadAsync(string target, string root, string? configuration,
        Func<string, IReadOnlyList<string>, TimeSpan, Task<ProcessResult>> start)
    {
        SortedSet<string> files = new(StringComparer.Ordinal);
        // Rule files and the project files that set properties, packages and SDK versions, in the solution's folder.
        Stack<string> pending = new([root]);
        while (pending.TryPop(out var folder))
        {
            foreach (var file in Directory.EnumerateFiles(folder).Where(IsRuleInput)) files.Add(file);
            foreach (var child in Directory.EnumerateDirectories(folder))
                if (!SolutionFolder.SkippedDirectories.Contains(Path.GetFileName(child)) && (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                    pending.Push(child);
        }
        for (var folder = Path.GetDirectoryName(root); folder is not null; folder = Path.GetDirectoryName(folder))
            foreach (var name in InheritedFiles)
                files.Add(Path.Combine(folder, name));

        // What MSBuild hands the compiler beyond that: rule files a package or an SDK brings in from its own folder
        // (ANcpLua.NET.Sdk's Config/*.editorconfig, for one), and the packages each project restored, analyzers among them.
        using var slots = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount, 1, 8));
        var projects = Projects(target);
        // The MSBuild files of the solution's folder and the Directory.* files above it, before a package's are added.
        var ownFiles = files.ToArray();
        List<Task<(IReadOnlyList<string> Files, IReadOnlyList<(string Framework, string NoWarn)> NoWarn)>> evaluating = [];
        foreach (var project in projects) evaluating.Add(EvaluateAsync(project, configuration, start, slots));
        var evaluations = await Task.WhenAll(evaluating).ConfigureAwait(false);
        SortedSet<string> restored = new(StringComparer.Ordinal);
        foreach (var file in evaluations.SelectMany(evaluated => evaluated.Files))
        {
            if (Path.GetFileName(file) != AssetsFile) files.Add(file);
            else foreach (var package in RestoredPackages(file)) restored.Add(package);
        }
        var noWarn = NoWarnIds.BeyondTheSdk(projects.Zip(evaluations, (project, evaluated) => (project, evaluated.NoWarn)), ownFiles, root);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files)
        {
            byte[] content;
            try { content = SHA256.HashData(await File.ReadAllBytesAsync(file).ConfigureAwait(false)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            hash.AppendData(Encoding.UTF8.GetBytes(file));
            hash.AppendData([0]);
            hash.AppendData(content);
        }
        hash.AppendData(Encoding.UTF8.GetBytes(string.Join('\n', restored)));
        return new(Convert.ToHexStringLower(hash.GetHashAndReset()), projects, noWarn);
    }

    private const string AssetsFile = "project.assets.json";

    // The packages and versions a restore selected. The rest of the file changes with settings that are no rule,
    // such as NuGetAudit, which this command's restore switches off and the repository's own build leaves on.
    private static string[] RestoredPackages(string assets)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(assets));
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("libraries", out var libraries) && libraries.ValueKind == JsonValueKind.Object
                ? [.. libraries.EnumerateObject().Select(library => library.Name)] : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    // Matches jb's one-hour inspection timeout so a second `ref warnings` on the same solution waits instead of failing early.
    public static readonly TimeSpan DefaultCacheLockTimeout = TimeSpan.FromHours(1);

    // Holds the exclusive lock for one jb cache folder until jb finishes inspecting.
    public sealed class CacheLease(string folder, FileStream lockFile) : IDisposable
    {
        public string Folder { get; } = folder;
        public void Dispose() => lockFile.Dispose();
    }

    // jb's cache folder for one solution and one jb. The folder is emptied when the key beside it names another
    // state of the rule inputs, or none. Callers running jb hold the returned lease until jb exits so concurrent
    // runs on the same solution with different rule states do not delete each other's cache mid-run.
    public static CacheLease AcquireCacheFolder(string cacheDirectory, string jb, string target, string key,
        TimeSpan? lockTimeout = null, TextWriter? progress = null, CancellationToken cancellationToken = default,
        TimeProvider? timeProvider = null)
    {
        var (folder, stamp, lockPath) = CachePaths(cacheDirectory, jb, target);
        var lockFile = AcquireCacheLock(lockPath, lockTimeout ?? DefaultCacheLockTimeout, progress, cancellationToken, timeProvider);
        return InitializeCacheFolder(folder, stamp, key, lockFile);
    }

    public static async Task<CacheLease> AcquireCacheFolderAsync(string cacheDirectory, string jb, string target, string key,
        TimeSpan? lockTimeout = null, TextWriter? progress = null, CancellationToken cancellationToken = default,
        TimeProvider? timeProvider = null)
    {
        var (folder, stamp, lockPath) = CachePaths(cacheDirectory, jb, target);
        var lockFile = await AcquireCacheLockAsync(lockPath, lockTimeout ?? DefaultCacheLockTimeout, progress, cancellationToken, timeProvider).ConfigureAwait(false);
        return InitializeCacheFolder(folder, stamp, key, lockFile);
    }

    public static string CacheFolder(string cacheDirectory, string jb, string target, string key)
    {
        using var lease = AcquireCacheFolder(cacheDirectory, jb, target, key);
        return lease.Folder;
    }

    private static (string Folder, string Stamp, string LockPath) CachePaths(string cacheDirectory, string jb, string target)
    {
        var name = $"{Path.GetFileNameWithoutExtension(target)}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(target)))[..16]}";
        var parent = Path.Combine(cacheDirectory, "inspectcode", jb);
        Directory.CreateDirectory(parent);
        var folder = Path.Combine(parent, name);
        return (folder, folder + ".rules", folder + ".lock");
    }

    private static CacheLease InitializeCacheFolder(string folder, string stamp, string key, FileStream lockFile)
    {
        try
        {
            string? known = null;
            try { known = File.ReadAllText(stamp).Trim(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            if (known != key && Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            Directory.CreateDirectory(folder);
            File.WriteAllText(stamp, key + "\n");
            return new(folder, lockFile);
        }
        catch
        {
            lockFile.Dispose();
            throw;
        }
    }

    internal static bool IsLockContention(IOException error)
    {
        if (error.GetType() != typeof(IOException)) return false;
        if (OperatingSystem.IsWindows())
            return error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);
        // POSIX EWOULDBLOCK / EAGAIN: 35 on macOS/BSD, 11 on Linux.
        return OperatingSystem.IsMacOS() ? error.HResult == 35 : error.HResult == 11;
    }

    internal static FileStream AcquireCacheLock(string lockPath, TimeSpan timeout, TextWriter? progress, CancellationToken cancellationToken,
        TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var announced = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when (IsLockContention(error) && clock.GetElapsedTime(started) < timeout)
            {
                if (!announced)
                {
                    announced = true;
                    progress?.WriteLine($"ref warnings: waiting for another run to release the inspection cache lock ({lockPath}).");
                }
                Thread.Sleep(25);
            }
            catch (IOException error) when (IsLockContention(error))
            {
                throw new InspectionException("cache-lock-timeout",
                    $"Timed out after {timeout.TotalSeconds:g}s waiting for the inspection cache lock held by another `ref warnings` run.",
                    lockPath);
            }
        }
    }

    internal static async Task<FileStream> AcquireCacheLockAsync(string lockPath, TimeSpan timeout, TextWriter? progress, CancellationToken cancellationToken,
        TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var announced = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when (IsLockContention(error) && clock.GetElapsedTime(started) < timeout)
            {
                if (!announced)
                {
                    announced = true;
                    if (progress is not null)
                        await progress.WriteLineAsync($"ref warnings: waiting for another run to release the inspection cache lock ({lockPath}).".AsMemory(), cancellationToken).ConfigureAwait(false);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(25), clock, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException error) when (IsLockContention(error))
            {
                throw new InspectionException("cache-lock-timeout",
                    $"Timed out after {timeout.TotalSeconds:g}s waiting for the inspection cache lock held by another `ref warnings` run.",
                    lockPath);
            }
        }
    }

    // The .NET projects of a solution, or the project itself.
    public static IReadOnlyList<string> Projects(string target)
    {
        if (!string.Equals(Path.GetExtension(target), ".sln", StringComparison.OrdinalIgnoreCase)) return ProjectInputs.FindProjects(target);
        var directory = Path.GetDirectoryName(target)!;
        return SolutionProject().Matches(File.ReadAllText(target))
            .Select(match => Path.GetFullPath(match.Groups[1].Value.Replace('\\', Path.DirectorySeparatorChar), directory))
            .Where(path => SolutionFolder.IsProject(path) && File.Exists(path))
            .Distinct(SolutionFolder.PathComparer).Order(StringComparer.Ordinal).ToArray();
    }

    private static bool IsRuleInput(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".globalconfig", StringComparison.OrdinalIgnoreCase)
            || name.Equals("global.json", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(name).ToLowerInvariant() is ".dotsettings" or ".props" or ".targets" or ".csproj" or ".fsproj" or ".vbproj";
    }

    // The rule files of a project, and its NoWarn for each target framework it is built for; the framework is ""
    // for a project that names one.
    private static async Task<(IReadOnlyList<string> Files, IReadOnlyList<(string Framework, string NoWarn)> NoWarn)> EvaluateAsync(string project,
        string? configuration, Func<string, IReadOnlyList<string>, TimeSpan, Task<ProcessResult>> start, SemaphoreSlim slots)
    {
        var outer = await EvaluateAsync(project, configuration, null, start, slots).ConfigureAwait(false);
        // A project built for several target frameworks reads its rule files, and its NoWarn, in the build of each one.
        if (outer.Frameworks.Count == 0) return (outer.Files, [("", outer.NoWarn)]);
        var inner = await Task.WhenAll(outer.Frameworks.Select(framework => EvaluateAsync(project, configuration, framework, start, slots))).ConfigureAwait(false);
        return ([.. outer.Files, .. inner.SelectMany(evaluated => evaluated.Files)],
            [.. outer.Frameworks.Zip(inner, (framework, evaluated) => (framework, evaluated.NoWarn))]);
    }

    private static async Task<(IReadOnlyList<string> Frameworks, IReadOnlyList<string> Files, string NoWarn)> EvaluateAsync(string project, string? configuration,
        string? framework, Func<string, IReadOnlyList<string>, TimeSpan, Task<ProcessResult>> start, SemaphoreSlim slots)
    {
        List<string> arguments = ["msbuild", project, "-nologo", "-v:q", "-getItem:EditorConfigFiles", "-getItem:GlobalAnalyzerConfigFiles",
            "-getProperty:ProjectAssetsFile", "-getProperty:TargetFramework", "-getProperty:TargetFrameworks", "-getProperty:NoWarn"];
        if (configuration is not null) arguments.Add("-p:Configuration=" + configuration);
        if (framework is not null) arguments.Add("-p:TargetFramework=" + framework);
        await slots.WaitAsync().ConfigureAwait(false);
        ProcessResult result;
        try { result = await start("dotnet", arguments, TimeSpan.FromMinutes(5)).ConfigureAwait(false); }
        finally { slots.Release(); }
        try
        {
            using var document = JsonDocument.Parse(result.Output);
            var properties = document.RootElement.GetProperty("Properties");
            var directory = Path.GetDirectoryName(project)!;
            List<string> files = [];
            if (SolutionFolder.Text(properties, "ProjectAssetsFile") is { Length: not 0 } assets) files.Add(Path.GetFullPath(assets, directory));
            if (document.RootElement.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Object)
                foreach (var item in items.EnumerateObject().Where(kind => kind.Value.ValueKind == JsonValueKind.Array).SelectMany(kind => kind.Value.EnumerateArray()))
                    if ((SolutionFolder.Text(item, "FullPath") ?? SolutionFolder.Text(item, "Identity")) is { Length: not 0 } path)
                        files.Add(Path.GetFullPath(path, directory));
            var single = SolutionFolder.Text(properties, "TargetFramework") is { Length: not 0 };
            var several = framework is not null || single ? []
                : (SolutionFolder.Text(properties, "TargetFrameworks") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return (several, files, SolutionFolder.Text(properties, "NoWarn") ?? "");
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InspectionException("evaluation-failed",
                $"MSBuild could not evaluate the project, so its rule files are not known:\n{SolutionFolder.LastLines(result.Output + "\n" + result.Error, 15)}", project);
        }
    }

    [GeneratedRegex("""^Project\("\{[^"]+\}"\)\s*=\s*"[^"]*",\s*"([^"]+)",""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SolutionProject();
}
