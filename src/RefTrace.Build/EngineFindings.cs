using System.Text.Json;
using System.Text.RegularExpressions;
using RefTrace.Core;

namespace RefTrace.Build;

// One diagnostic as one engine reported it. Path is relative to the solution folder with forward slashes,
// and empty when the diagnostic names no file.
public sealed record EngineFinding(string Level, string Code, string Path, int Line, string Message)
{
    public string Help { get; init; } = "";
    public string Category { get; init; } = "";
    // Rider only: compiler, compiler-error, roslyn or inspection.
    public string RiderKind { get; init; } = "";
    // Build only: the project that reported it.
    public string Project { get; init; } = "";
    // Build only: the file of an SDK or a package that raised it, with the line, when the finding is listed at
    // its project instead.
    public string RaisedIn { get; init; } = "";
}

public static partial class DiagnosticSources
{
    // A diagnostic ID is letters followed by digits; the letters tell which tool produced it.
    private static readonly Dictionary<string, string> BuildSources = new(StringComparer.Ordinal)
    {
        ["CS"] = "C# compiler",
        ["BC"] = "Visual Basic compiler",
        ["FS"] = "F# compiler",
        ["CA"] = ".NET code analysis, built into the SDK",
        ["IDE"] = ".NET code-style analyzers, built into the SDK",
        ["SYSLIB"] = ".NET library analyzer or source generator",
        ["IL"] = "trimming and NativeAOT analysis (ILLink), built into the SDK",
        ["NETSDK"] = ".NET SDK",
        ["NU"] = "NuGet restore",
        ["MSB"] = "MSBuild"
    };

    public static string Of(string code)
    {
        // A task or a tool that the build runs can log a warning without an ID (`tool : warning : text`).
        if (code.Length == 0) return "a task or a tool of the build, which gives this message no ID";
        var match = DiagnosticId().Match(code);
        return match.Success && BuildSources.TryGetValue(match.Groups["prefix"].Value.ToUpperInvariant(), out var source)
            ? source
            : "analyzer from a package or project reference";
    }

    // The kind and the diagnostic ID of an InspectCode rule ID. Rider names some compiler warnings together,
    // as in CSharpWarnings::CS1574,CS1584,CS1581,CS1580 for a reference in an XML comment that cannot be
    // resolved: six of jb 2026.3.1's 3,232 rules are such a list (its --dumpIssuesTypes, read on 2026-12-10).
    // The code is then the list as Rider writes it, and the compiler reports one of them.
    public static (string Kind, string Code) RiderKind(string ruleId)
    {
        if (ruleId.EndsWith("CSharpErrors", StringComparison.Ordinal)) return ("compiler-error", "");
        var separator = ruleId.IndexOf("::", StringComparison.Ordinal);
        if (separator >= 0)
        {
            var code = ruleId[(separator + 2)..];
            if (ruleId[..separator].EndsWith("Warnings", StringComparison.Ordinal) && code.Split(',').All(IsDiagnosticId))
                return ("compiler", code.ToUpperInvariant());
            ruleId = code;
        }
        return IsDiagnosticId(ruleId) ? ("roslyn", ruleId.ToUpperInvariant()) : ("inspection", ruleId);
    }

    private static bool IsDiagnosticId(string text) => DiagnosticId().IsMatch(text);

    // A path as the report names it: relative to the solution folder, or unchanged when it lies outside.
    internal static string Relative(string path, string root, string? baseDirectory = null)
        => Within(path, root, baseDirectory) ?? path;

    // The path relative to the solution folder, with forward slashes; null when it lies outside.
    internal static string? Within(string path, string root, string? baseDirectory = null)
    {
        string relative;
        try { relative = Path.GetRelativePath(root, Path.GetFullPath(path, baseDirectory ?? root)); }
        catch (ArgumentException) { return null; }
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
            return null;
        return relative.Replace('\\', '/');
    }

    [GeneratedRegex(@"^(?<prefix>[A-Za-z]+)\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex DiagnosticId();
}

public static partial class BuildEvents
{
    private static readonly HashSet<string> Tools = [with(StringComparer.OrdinalIgnoreCase), "CSC", "MSBUILD", "EXEC"];

    // The warnings and errors of a build as RefTrace's logger wrote them, one JSON object per line. A project
    // built for several target frameworks raises each diagnostic once per framework, and a target that runs in
    // the restore and in the build raises its warning in both, as NETSDK1212 was (SDK 11.0.101, 2026-12-10);
    // one copy is kept.
    public static IReadOnlyList<EngineFinding> Parse(string lines, string root)
    {
        List<EngineFinding> findings = [];
        Dictionary<(string, string, int, string, string), int> seen = [];
        foreach (var raw in lines.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            JsonDocument document;
            try { document = JsonDocument.Parse(raw); }
            catch (JsonException error)
            {
                throw new InspectionException("invalid-artifact", "The diagnostics that the build logged have a line that is no JSON: " + error.Message);
            }
            using (document)
            {
                var raised = document.RootElement;
                // A project that the build started, which Started reads.
                if (raised.ValueKind == JsonValueKind.Object && raised.TryGetProperty("started", out _)) continue;
                var message = (SolutionFolder.Text(raised, "message") ?? "").ReplaceLineEndings("\n").Trim();
                var help = "";
                if (HelpSuffix().Match(message) is { Success: true } suffix)
                {
                    help = suffix.Groups["url"].Value;
                    message = message[..suffix.Index];
                }
                var project = SolutionFolder.Text(raised, "project") ?? "";
                var file = SolutionFolder.Text(raised, "file") ?? "";
                var line = raised.TryGetProperty("line", out var number) && number.TryGetInt32(out var value) ? value : 0;
                // MSBuild names a relative path as the project's task saw it, from the project's folder.
                var projectDirectory = project.Length != 0 && Path.IsPathRooted(project) ? Path.GetDirectoryName(project) : null;
                // MSBuild takes the origin of a tool's line as the file: `ld : warning : text` comes with the file
                // `ld`. A name without a folder, an extension and a line is such a tool's and no file of the
                // solution. It stays in the message, unless it is CSC, MSBUILD or EXEC, which name the compiler,
                // the engine and the task that ran a tool.
                var tool = file.Length != 0 && (Tools.Contains(file) || (line == 0 && Path.GetFileName(file) == file && !Path.HasExtension(file)));
                if (tool && !Tools.Contains(file)) message = $"{file}: {message}";
                var located = file.Length != 0 && !tool;
                var inside = located ? DiagnosticSources.Within(file, root, projectDirectory) : null;
                var path = located ? inside ?? file : "";
                var ownProject = project.Length == 0 ? null : DiagnosticSources.Within(project, root);
                var raisedIn = "";
                if (located && inside is null && Path.GetExtension(file).ToLowerInvariant() is ".targets" or ".props")
                {
                    var full = Path.GetFullPath(file, projectDirectory ?? root);
                    // A Directory.Build.targets in a folder above the solution's is found by its name from every
                    // project below it and belongs to the repository: it is named from the solution's folder.
                    if (SolutionFolder.IsWithin(root, Path.GetDirectoryName(full)!)) path = SolutionFolder.Shown(full, root);
                    // Any other .targets or .props file out there is an SDK's or a package's, or shared with
                    // another solution, at a path that each machine spells its own way. What it raises for a
                    // project of the solution is listed at that project, where the property that causes it is set.
                    else if (ownProject is not null)
                    {
                        raisedIn = line == 0 ? Path.GetFileName(file) : $"{Path.GetFileName(file)}:{line}";
                        (path, line) = (ownProject, 0);
                    }
                }
                var finding = new EngineFinding(SolutionFolder.Text(raised, "level") == "error" ? "error" : "warning",
                    (SolutionFolder.Text(raised, "code") ?? "").ToUpperInvariant(), path, line, message)
                {
                    Help = help, Project = ownProject ?? project, RaisedIn = raisedIn
                };
                var key = (finding.Code, finding.Path, finding.Line, finding.Message, finding.Project);
                if (seen.TryGetValue(key, out var existing))
                {
                    if (finding.Level == "error" && findings[existing].Level != "error")
                        findings[existing] = finding;
                }
                else
                {
                    seen[key] = findings.Count;
                    findings.Add(finding);
                }
            }
        }
        return findings;
    }

    // The .NET project files that the build started, as the logger wrote them: each once, with its full path.
    // A line that is no JSON is Parse's to report.
    public static IReadOnlyList<string> Started(string lines)
    {
        SortedSet<string> projects = new(StringComparer.Ordinal);
        foreach (var raw in lines.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                using var document = JsonDocument.Parse(raw);
                if (SolutionFolder.Text(document.RootElement, "started") is { Length: not 0 } project && SolutionFolder.IsProject(project))
                    projects.Add(Spelled(project));
            }
            catch (JsonException) { }
        }
        return [.. projects];

        // A link that cannot be resolved, such as a loop, keeps the path as MSBuild gave it.
        static string Spelled(string path)
        {
            try { return PathSpelling.RealPath(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return path; }
        }
    }

    [GeneratedRegex(@"\s+\((?<url>https?://[^\s()]+)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex HelpSuffix();
}

public sealed record InspectCodeReport(string ToolName, IReadOnlyList<EngineFinding> Findings);

public static partial class InspectCodeSarif
{
    public const string DefaultToolName = "JetBrains Inspect Code";

    // Reads the SARIF report of jb inspectcode. A report that is no SARIF run, or that records an
    // unsuccessful run, is an error: its findings would be incomplete.
    public static InspectCodeReport Parse(string json, string root)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException error)
        {
            throw new InspectionException("invalid-artifact", "InspectCode's report is not valid JSON: " + error.Message);
        }
        using (document)
        {
            if (SolutionFolder.Child(document.RootElement, "runs") is not { ValueKind: JsonValueKind.Array } runs || runs.GetArrayLength() == 0)
                throw new InspectionException("invalid-artifact", "InspectCode's report contains no SARIF run.");
            List<EngineFinding> findings = [];
            var toolName = "";
            foreach (var run in runs.EnumerateArray())
            {
                if (SolutionFolder.Child(run, "results") is not { ValueKind: JsonValueKind.Array } results)
                    throw new InspectionException("invalid-artifact", "InspectCode's report contains a run without results.");
                if (SolutionFolder.Items(SolutionFolder.Child(run, "invocations")).Any(invocation => SolutionFolder.Child(invocation, "executionSuccessful") is { ValueKind: JsonValueKind.False }))
                    throw new InspectionException("inspection-failed", "InspectCode's report records an unsuccessful run.");
                var driver = SolutionFolder.Child(SolutionFolder.Child(run, "tool"), "driver");
                if (toolName.Length == 0) toolName = Text(SolutionFolder.Child(driver, "fullName"));
                Dictionary<string, string> bases = new(StringComparer.Ordinal);
                if (SolutionFolder.Child(run, "originalUriBaseIds") is { ValueKind: JsonValueKind.Object } baseIds)
                    foreach (var item in baseIds.EnumerateObject())
                        bases[item.Name] = LocalPath(Text(SolutionFolder.Child(item.Value, "uri")));
                Dictionary<string, (string Help, string Category, string Level)> rules = new(StringComparer.Ordinal);
                foreach (var rule in SolutionFolder.Items(SolutionFolder.Child(driver, "rules")))
                {
                    // A rule can belong to one category per language; keep the C# one when there is one.
                    var categories = SolutionFolder.Items(SolutionFolder.Child(rule, "relationships"))
                        .Select(relationship => Text(SolutionFolder.Child(SolutionFolder.Child(relationship, "target"), "id")))
                        .Where(category => category.Length != 0).ToArray();
                    var category = categories.FirstOrDefault(c => c.StartsWith("CSHARP.", StringComparison.Ordinal))
                        ?? categories.FirstOrDefault() ?? "";
                    rules[Text(SolutionFolder.Child(rule, "id"))] = (Text(SolutionFolder.Child(rule, "helpUri")), category,
                        Text(SolutionFolder.Child(SolutionFolder.Child(rule, "defaultConfiguration"), "level")));
                }
                foreach (var result in results.EnumerateArray())
                {
                    var ruleId = Text(SolutionFolder.Child(result, "ruleId"));
                    var (kind, code) = DiagnosticSources.RiderKind(ruleId);
                    (string Help, string Category, string Level) rule = rules.GetValueOrDefault(ruleId, ("", "", ""));
                    // Rider names six compiler warnings as inspections of its own, such as UnusedVariable.Compiler
                    // for CS0168 (jb 2026.3.1); their help page is the compiler's page for the diagnostic.
                    if (kind == "inspection" && rule.Category.EndsWith(".CompilerWarnings", StringComparison.Ordinal)
                        && CompilerPage().Match(rule.Help) is { Success: true } page)
                        (kind, code) = ("compiler", "CS" + page.Groups[1].Value);
                    var location = SolutionFolder.Child(SolutionFolder.Items(SolutionFolder.Child(result, "locations")).FirstOrDefault(), "physicalLocation");
                    var artifact = SolutionFolder.Child(location, "artifactLocation");
                    var uri = LocalPath(Text(SolutionFolder.Child(artifact, "uri")));
                    var path = "";
                    if (uri.Length != 0)
                    {
                        var baseDirectory = bases.TryGetValue(Text(SolutionFolder.Child(artifact, "uriBaseId")), out var known) && known.Length != 0 ? known : root;
                        path = DiagnosticSources.Relative(uri, root, baseDirectory);
                    }
                    findings.Add(new EngineFinding(Level(result, rule.Level), code, path,
                        SolutionFolder.Child(SolutionFolder.Child(location, "region"), "startLine") is { ValueKind: JsonValueKind.Number } line && line.TryGetInt32(out var number) ? number : 0,
                        Text(SolutionFolder.Child(SolutionFolder.Child(result, "message"), "text")))
                    {
                        Help = rule.Help,
                        Category = rule.Category.StartsWith("CSHARP.", StringComparison.Ordinal) ? rule.Category["CSHARP.".Length..] : rule.Category,
                        RiderKind = kind
                    });
                }
            }
            return new(toolName.Length == 0 ? DefaultToolName : toolName, findings);
        }
    }

    // SARIF 2.1.0, 3.27.10: a result without a level takes its rule's default, and one that is no failure has none.
    private static string Level(JsonElement result, string ruleDefault)
    {
        if (Text(SolutionFolder.Child(result, "level")) is { Length: not 0 } level) return level;
        if (Text(SolutionFolder.Child(result, "kind")) is { Length: not 0 } kind && kind != "fail") return "none";
        return ruleDefault.Length == 0 ? "warning" : ruleDefault;
    }

    [GeneratedRegex(@"^https://learn\.microsoft\.com/[^?#]*/cs(\d{4})/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CompilerPage();

    private static string LocalPath(string uri)
        => uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile
            ? parsed.LocalPath
            : Uri.UnescapeDataString(uri);

    private static string Text(JsonElement? element)
        => element is { ValueKind: JsonValueKind.String } value ? value.GetString() ?? "" : "";
}
