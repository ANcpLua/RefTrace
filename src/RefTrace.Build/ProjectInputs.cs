using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using RefTrace.Core;

namespace RefTrace.Build;

public sealed record ProjectInput(string? ProjectPath, string AssetsPath, string? SdkVersion = null);

public static partial class ProjectInputs
{
    public static IReadOnlyList<string> FindProjects(string input)
    {
        var path = Path.GetFullPath(input);
        if (File.Exists(path))
        {
            if (SolutionFolder.IsSolution(path)) return ReadSolution(path);
            if (!SolutionFolder.IsProject(path)) throw new InspectionException("invalid-argument", "Expected a .csproj, .fsproj, .vbproj, .slnx or .sln solution or project directory.", path);
            return [path];
        }
        if (!Directory.Exists(path)) throw new InspectionException("path-not-found", "The project input does not exist.", path);
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var directory))
        {
            files.AddRange(Directory.EnumerateFiles(directory).Where(SolutionFolder.IsProject));
            foreach (var child in Directory.EnumerateDirectories(directory))
                if (!SolutionFolder.SkippedDirectories.Contains(Path.GetFileName(child)) && (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                    pending.Push(child);
        }
        return files.Order(StringComparer.Ordinal).ToArray();
    }

    // A directory with one solution means that solution, as in `ref warnings`.
    public static string ResolveInput(string input)
    {
        var path = Path.GetFullPath(input);
        return Directory.Exists(path) && new[] { "*.slnx", "*.sln" }.Select(pattern => Directory.GetFiles(path, pattern)).FirstOrDefault(files => files.Length != 0) is [var solution]
            ? solution : path;
    }

    // Every project of a solution or directory; a project or a restored assets file stands for itself.
    public static IReadOnlyList<string> FindInputs(string input)
    {
        var path = ResolveInput(input);
        var isAssets = !SolutionFolder.IsProject(path) && !SolutionFolder.IsSolution(path) && !Directory.Exists(path);
        if (!Path.Exists(path)) throw new InspectionException(isAssets ? "file-not-found" : "path-not-found",
            "No project, folder or assets file has this path. To ask for a package: ref why <package> [<project>].", path);
        if (isAssets) return [path];
        var projects = FindProjects(path);
        return projects.Count != 0 ? projects : throw new InspectionException("project-not-found", SolutionFolder.IsSolution(path)
            ? "No .NET project was found in this solution." : "No .NET project was found in this directory.", path);
    }

    public static async Task<ProjectInput> ResolveAsync(string input, CancellationToken cancellationToken = default)
    {
        var inputs = FindInputs(input);
        if (inputs.Count != 1) throw new InspectionException("ambiguous-project", "Choose one project.", Path.GetFullPath(input), inputs);
        return SolutionFolder.IsProject(inputs[0]) ? await EvaluateAsync(inputs[0], cancellationToken).ConfigureAwait(false) : new(null, inputs[0]);
    }

    public static async Task<ProjectInput> EvaluateAsync(string project, CancellationToken cancellationToken = default)
    {
        project = Path.GetFullPath(project);
        var directory = Path.GetDirectoryName(project)!;
        var evaluation = await ProcessCapture.RunAsync("dotnet",
            ["msbuild", project, "-nologo", "-verbosity:quiet", "-getProperty:ProjectAssetsFile,MSBuildProjectExtensionsPath,NETCoreSdkVersion"],
            directory, TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
        if (evaluation.ExitCode != 0)
            throw new InspectionException("evaluation-failed", CombineOutput(evaluation), project);
        using var document = JsonDocument.Parse(evaluation.Output);
        if (!document.RootElement.TryGetProperty("Properties", out var properties))
            throw new InspectionException("evaluation-failed", "MSBuild did not identify a restore assets file.", project);
        var recordedAssets = properties.TryGetProperty("ProjectAssetsFile", out var assetsProperty) ? assetsProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(recordedAssets))
        {
            // The outer evaluation of a multi-targeted project gets ProjectAssetsFile only from the props file that
            // restore generates. Before the first restore it is empty; restore writes the file to this directory.
            var extensions = properties.TryGetProperty("MSBuildProjectExtensionsPath", out var extensionsProperty) ? extensionsProperty.GetString() : null;
            if (string.IsNullOrWhiteSpace(extensions))
                throw new InspectionException("evaluation-failed", "MSBuild did not identify a restore assets file.", project);
            recordedAssets = Path.Combine(extensions, "project.assets.json");
        }
        var assets = Path.GetFullPath(recordedAssets, directory);
        if (!File.Exists(assets)) throw Unrestored(project, assets, "Restore this project before inspecting its dependencies.");
        var stream = File.OpenRead(assets);
        await using var streamLifetime = stream.ConfigureAwait(false);
        using var restored = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!restored.RootElement.TryGetProperty("project", out var metadata)
            || !metadata.TryGetProperty("restore", out var restore)
            || !restore.TryGetProperty("projectPath", out var recorded)
            || string.IsNullOrWhiteSpace(recorded.GetString())
            || !SamePath(Path.GetFullPath(recorded.GetString()!, directory), project))
            throw new InspectionException("mismatched-assets", "The resolved assets file does not identify this project. Restore the project again.", assets);
        return new(project, assets, properties.TryGetProperty("NETCoreSdkVersion", out var sdk) ? sdk.GetString() : null);
    }

    // dotnet restore has nothing to do for packages.config, so the advice to run it would lead nowhere.
    internal static InspectionException Unrestored(string project, string assets, string advice)
        => File.Exists(Path.Combine(Path.GetDirectoryName(project)!, "packages.config")) && !File.ReadAllText(project).Contains("Sdk=", StringComparison.Ordinal)
            ? new("unsupported-project", $"{Path.GetFileName(project)} uses packages.config, which ref does not read.", project)
            : new("restore-required", advice, assets);

    // Reason says why dotnet takes this SDK here; an SDK directory that was named itself has none.
    public static async Task<(string Directory, string? Reason)> ResolveSdkAsync(string input, CancellationToken cancellationToken = default)
    {
        var path = Path.GetFullPath(input);
        var directory = File.Exists(path) ? Path.GetDirectoryName(path) : path;
        if (!Directory.Exists(directory)) throw new InspectionException("directory-not-found", "SDK selection directory does not exist.", directory);
        if (File.Exists(Path.Combine(directory, "dotnet.dll")) && Directory.Exists(Path.Combine(directory, "Sdks"))) return (directory, null);
        var version = await ProcessCapture.RunAsync("dotnet", ["--version"], directory, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        if (version.ExitCode != 0) throw new InspectionException("sdk-unavailable", CombineOutput(version), directory);
        var installed = await ProcessCapture.RunAsync("dotnet", ["--list-sdks"], directory, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        var prefix = version.Output.Trim() + " [";
        var entries = installed.Output.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith(prefix, StringComparison.Ordinal) && line.EndsWith(']')).Distinct(StringComparer.Ordinal).ToArray();
        if (installed.ExitCode != 0 || entries.Length == 0) throw new InspectionException("sdk-unavailable", "The selected SDK could not be located in dotnet --list-sdks.", directory);
        if (entries.Length != 1) throw new InspectionException("ambiguous-sdk", "More than one installation matches the selected SDK. Supply its directory explicitly.", directory, entries);
        var entry = entries[0];
        directory = PathSpelling.RealPath(directory);
        var (globalJson, asked, policy) = SolutionFolder.GlobalJson(directory);
        var reason = globalJson is null ? "No global.json here or above: dotnet takes the newest installed SDK."
            : Path.GetFullPath(globalJson, directory) + (asked is null ? " names no SDK version, or is no valid JSON, so dotnet takes the newest installed SDK."
                : $" asks for {asked}{(policy is null ? "" : ", rollForward " + policy)}.");
        return (Path.Combine(entry[prefix.Length..^1], version.Output.Trim()), reason);
    }

    private static IReadOnlyList<string> ReadSolution(string path)
    {
        XDocument document;
        try
        {
            // A classic .sln lists its projects as text. In the shape of a .slnx, the rules below hold for both.
            document = Path.GetExtension(path).Equals(".sln", StringComparison.OrdinalIgnoreCase)
                ? new(new XElement("Solution", SolutionProject().Matches(File.ReadAllText(path))
                    .Select(match => new XElement("Project", new XAttribute("Path", match.Groups[1].Value)))))
                : SolutionFolder.LoadXml(path, LoadOptions.SetLineInfo);
        }
        catch (XmlException error)
        {
            throw new InspectionException("invalid-solution", "Malformed XML in the .slnx solution: " + error.Message, path);
        }
        if (document.Root?.Name != "Solution")
            throw new InspectionException("invalid-solution", "Expected a <Solution> root element without an XML namespace in the .slnx file.", path);
        var directory = Path.GetDirectoryName(path)!;
        HashSet<string> seen = [with(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];
        var projects = new List<string>();
        var entries = document.Root.Elements("Project")
            .Concat(document.Root.Elements("Folder").SelectMany(folder => folder.Elements("Project")));
        foreach (var entry in entries)
        {
            var relativePath = (string?)entry.Attribute("Path");
            var line = ((IXmlLineInfo)entry).LineNumber;
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new InspectionException("invalid-solution", $"Project at line {line} must have a non-empty Path attribute.", path);
            if (!SolutionFolder.IsProject(relativePath)) continue;
            string project;
            try
            {
                project = Path.GetFullPath(relativePath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar), directory);
            }
            catch (ArgumentException error)
            {
                throw new InspectionException("invalid-solution", $"Project Path '{relativePath}' at line {line} is invalid: {error.Message}", path);
            }
            if (!File.Exists(project))
                throw new InspectionException("file-not-found", $"Solution '{path}' references missing project '{relativePath}'. Restore the file or update its Path in the solution.", project);
            if (seen.Add(PathSpelling.RealPath(project)))
                projects.Add(project);
        }
        return projects.Order(StringComparer.Ordinal).ToArray();
    }

    private static string CombineOutput(ProcessResult result)
        => string.Join('\n', new[] { result.Error.Trim(), result.Output.Trim() }.Where(text => text.Length != 0));

    private static bool SamePath(string first, string second) => string.Equals(
        PathSpelling.RealPath(first), PathSpelling.RealPath(second),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    [GeneratedRegex("""^Project\("\{[^"]+\}"\)\s*=\s*"[^"]*",\s*"([^"]+)",""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SolutionProject();
}
