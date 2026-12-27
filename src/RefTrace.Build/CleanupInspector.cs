using System.Security.Cryptography;
using System.Text.RegularExpressions;
using RefTrace.Core;

namespace RefTrace.Build;

public sealed record CleanupOptions(IReadOnlyList<string> Files, string Solution = ".", string? Profile = null, string? Configuration = null);

public sealed record CleanedFile(string Path, bool Changed);

// Verdict is fail when a file outside the named ones changed while jb ran, else pass. Origin is tool-manifest
// or global. WatchedOtherFiles is false outside a Git working tree, where no other file could be compared.
public sealed record CleanupReport(string Solution, string Root, string Verdict, string Tool, string Origin, string? Manifest,
    string? PinnedVersion, string Profile, IReadOnlyList<CleanedFile> Files, bool WatchedOtherFiles,
    IReadOnlyList<string> OtherChanges, IReadOnlyList<string> Notes);

// Rider's cleanup (jb cleanupcode) on the named files only. Several agents can edit one checkout at the same
// time, and a cleanup of the whole solution would rewrite their files too.
public static partial class CleanupInspector
{
    // Formatting and syntax style only: it keeps member order and usings, so the diff stays about the change.
    public const string DefaultProfile = "Built-in: Reformat & Apply Syntax Style";

    public static async Task<CleanupReport> RunAsync(CleanupOptions options, MachineHost host,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var profile = options.Profile ?? DefaultProfile;
        var target = WarningsInspector.ResolveTarget(options.Solution, host.CurrentDirectory);
        if (!SolutionFolder.IsSolution(target))
            throw new InspectionException("invalid-argument",
                "cleanup needs a solution, because jb cleanupcode reads source files through it. Name the .slnx or .sln with --solution.", target);
        var root = Path.GetDirectoryName(target)!;
        if (options.Files.Count == 0) throw new InspectionException("invalid-argument", "Name the files to clean up.");
        if (options.Files.FirstOrDefault(SolutionFolder.IsSolution) is { } solution)
            throw new InspectionException("invalid-argument", "This is a solution, not a file to clean up. Name it with --solution.",
                Path.GetFullPath(solution, host.CurrentDirectory));
        var files = options.Files.Select(file => SolutionFolder.NamedFile(file, host.CurrentDirectory, root, "cleanup"))
            .Distinct(SolutionFolder.PathComparer).Order(StringComparer.Ordinal).ToArray();
        var environment = SolutionFolder.Environment(root);
        Task<ProcessResult> Start(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
            => host.Run(new(executable, arguments, root, timeout, environment), cancellationToken);

        var preflight = await Task.WhenAll(Start("dotnet", ["--version"], TimeSpan.FromMinutes(1)),
            Start("dotnet", SolutionFolder.LocalToolsCommand, TimeSpan.FromMinutes(1))).ConfigureAwait(false);
        if (preflight[0].ExitCode != 0 || string.IsNullOrWhiteSpace(preflight[0].Output))
            throw new InspectionException("sdk-unavailable", "dotnet could not select an SDK for this folder: " + SolutionFolder.FirstLines(preflight[0]), root);
        var pin = SolutionFolder.PinnedJb(preflight[1], root);

        var before = files.ToDictionary(file => file, file => Digest(Path.Combine(root, file)), SolutionFolder.PathComparer);
        var othersBefore = await WorkingTreeChangesAsync(root, Start).ConfigureAwait(false);
        // --include takes paths relative to the solution folder, separated by ';' (measured with jb 2026.3.1).
        // jb builds the solution before it cleans up, so it resolves the names its style rules depend on.
        List<string> arguments = ["cleanupcode", target, $"--profile={profile}", "--include=" + string.Join(';', files),
            $"--caches-home={Path.Combine(host.CacheDirectory, "cleanupcode", pin?.Version ?? "global")}", "--no-updates",
            $"--dotnetcoresdk={preflight[0].Output.Trim()}", $"--disable-settings-layers={string.Join(';', SolutionFolder.DisabledSettingsLayers)}"];
        if (options.Configuration is not null) arguments.Add($"--properties=Configuration={options.Configuration}");
        ProcessResult result;
        if (pin is not null) result = await Start("dotnet", ["tool", "run", "jb", "--", .. arguments], TimeSpan.FromHours(1)).ConfigureAwait(false);
        else
        {
            try { result = await Start("jb", arguments, TimeSpan.FromHours(1)).ConfigureAwait(false); }
            catch (System.ComponentModel.Win32Exception)
            {
                throw new InspectionException("tool-unavailable",
                    $"`jb` is not on PATH and no tool manifest pins it. Add it to the repository with `dotnet new tool-manifest` and `dotnet tool install {InspectCodeNotes.ToolPackage}`.");
            }
        }
        var text = result.Output + "\n" + result.Error;
        if (result.ExitCode != 0)
            throw new InspectionException("cleanup-failed",
                $"jb cleanupcode failed (exit {result.ExitCode}):\n{SolutionFolder.LastLines(text, 15)}"
                + (text.Contains("dotnet tool restore", StringComparison.Ordinal) ? "\nRun `dotnet tool restore` in the repository, then this command again." : ""),
                target);

        var cleaned = files.Select(file => new CleanedFile(file, !Same(Digest(Path.Combine(root, file)), before[file]))).ToArray();
        var othersAfter = await WorkingTreeChangesAsync(root, Start).ConfigureAwait(false);
        // jb's build writes into bin and obj; build output is not an edit.
        var stray = othersBefore is null || othersAfter is null ? []
            : othersBefore.Keys.Union(othersAfter.Keys, SolutionFolder.PathComparer)
                .Where(path => !before.ContainsKey(path)
                    && (othersBefore.TryGetValue(path, out var beforeHash) != othersAfter.TryGetValue(path, out var afterHash) || !Same(beforeHash, afterHash))
                    && !path.Split('/')[..^1].Any(folder => folder.Equals("bin", StringComparison.OrdinalIgnoreCase) || folder.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                .Order(StringComparer.Ordinal).ToArray();
        List<string> notes = [];
        if (pin is null)
            notes.Add($"No tool manifest pins {InspectCodeNotes.ToolPackage}, so this run used the global jb, and another machine can format differently. "
                + $"Pin it with `dotnet new tool-manifest` and `dotnet tool install {InspectCodeNotes.ToolPackage}`.");
        if (othersBefore is null || othersAfter is null)
            notes.Add("This folder is in no Git working tree, so files other than the named ones were not watched.");
        return new(target, root, stray.Length == 0 ? "pass" : "fail",
            ToolName().Match(text) is { Success: true } name ? $"JetBrains Cleanup Code {name.Groups[1].Value}" : "JetBrains Cleanup Code",
            pin is null ? "global" : "tool-manifest", pin is null ? null : SolutionFolder.Shown(pin.Manifest, root), pin?.Version,
            profile, cleaned, othersBefore is not null && othersAfter is not null, stray, notes);
    }

    // The files Git reports as changed or new below root, relative to root, each with the hash of its content
    // (null for one that is gone); null outside a Git working tree.
    private static async Task<Dictionary<string, byte[]?>?> WorkingTreeChangesAsync(string root,
        Func<string, IReadOnlyList<string>, TimeSpan, Task<ProcessResult>> start)
    {
        ProcessResult status, prefix;
        try
        {
            status = await start("git", ["--no-optional-locks", "status", "--porcelain=v1", "-z", "--untracked-files=all", "--", "."], TimeSpan.FromMinutes(5)).ConfigureAwait(false);
            if (status.ExitCode != 0) return null;
            // Git names each file from the top of the working tree; this is root's own path from there.
            prefix = await start("git", ["rev-parse", "--show-prefix"], TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
        if (prefix.ExitCode != 0) return null;
        var below = prefix.Output.TrimEnd('\r', '\n');
        Dictionary<string, byte[]?> changes = new(SolutionFolder.PathComparer);
        var entries = status.Output.Split('\0');
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            if (entry.Length < 4) continue;
            // With -z, a rename or a copy names its old path in the next entry.
            if (entry[0] is 'R' or 'C' || entry[1] is 'R' or 'C') index++;
            if (!entry.AsSpan(3).StartsWith(below, SolutionFolder.PathComparison)) continue;
            var path = entry[(3 + below.Length)..];
            changes[path] = Digest(Path.Combine(root, path));
        }
        return changes;
    }

    private static byte[]? Digest(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return SHA256.HashData(stream);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool Same(byte[]? first, byte[]? second)
        => first is null || second is null ? first is null && second is null : first.AsSpan().SequenceEqual(second);

    [GeneratedRegex(@"Cleanup ?Code\s+(\d+(?:\.\d+)*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ToolName();
}
