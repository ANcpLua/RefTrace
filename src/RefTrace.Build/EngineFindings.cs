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
        var match = DiagnosticId().Match(code);
        return match.Success && BuildSources.TryGetValue(match.Groups["prefix"].Value.ToUpperInvariant(), out var source)
            ? source
            : "analyzer from a package or project reference";
    }

    // The kind and the diagnostic ID of an InspectCode rule ID.
    public static (string Kind, string Code) RiderKind(string ruleId)
    {
        if (ruleId.EndsWith("CSharpErrors", StringComparison.Ordinal)) return ("compiler-error", "");
        var separator = ruleId.IndexOf("::", StringComparison.Ordinal);
        if (separator >= 0)
        {
            var code = ruleId[(separator + 2)..];
            if (ruleId[..separator].EndsWith("Warnings", StringComparison.Ordinal) && IsDiagnosticId(code))
                return ("compiler", code.ToUpperInvariant());
            ruleId = code;
        }
        return IsDiagnosticId(ruleId) ? ("roslyn", ruleId.ToUpperInvariant()) : ("inspection", ruleId);
    }

    private static bool IsDiagnosticId(string text) => DiagnosticId().IsMatch(text);

    // A path as the report names it: relative to the solution folder, or unchanged when it lies outside.
    internal static string Relative(string path, string root, string? baseDirectory = null)
    {
        string relative;
        try { relative = Path.GetRelativePath(root, Path.GetFullPath(path, baseDirectory ?? root)); }
        catch (ArgumentException) { return path; }
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
            return path;
        return relative.Replace('\\', '/');
    }

    [GeneratedRegex(@"^(?<prefix>[A-Za-z]+)\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex DiagnosticId();
}

public static partial class BuildOutput
{
    private static readonly HashSet<string> Tools = [with(StringComparer.OrdinalIgnoreCase), "CSC", "MSBUILD", "EXEC"];

    // The warnings and errors in the console output of dotnet build. A project built for several target
    // frameworks repeats each diagnostic once per framework; one copy is kept.
    public static IReadOnlyList<EngineFinding> Parse(string text, string root)
    {
        List<EngineFinding> findings = [];
        HashSet<(string, string, int, string, string)> seen = [];
        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Line().Match(raw.Trim());
            if (!match.Success) continue;
            var message = match.Groups["msg"].Value;
            var help = "";
            if (HelpSuffix().Match(message) is { Success: true } suffix)
            {
                help = suffix.Groups["url"].Value;
                message = message[..suffix.Index];
            }
            var project = match.Groups["project"].Success ? match.Groups["project"].Value.Split("::")[0] : "";
            var file = match.Groups["file"].Value;
            // MSBuild prints a relative path as the project's task saw it, from the project's folder.
            var projectDirectory = project.Length != 0 && Path.IsPathRooted(project) ? Path.GetDirectoryName(project) : null;
            var finding = new EngineFinding(match.Groups["level"].Value, match.Groups["code"].Value.ToUpperInvariant(),
                Tools.Contains(file) ? "" : DiagnosticSources.Relative(file, root, projectDirectory),
                match.Groups["line"].Success ? int.Parse(match.Groups["line"].Value, System.Globalization.CultureInfo.InvariantCulture) : 0,
                message)
            {
                Help = help,
                Project = project.Length == 0 ? "" : DiagnosticSources.Relative(project, root)
            };
            if (seen.Add((finding.Code, finding.Path, finding.Line, finding.Message, finding.Project))) findings.Add(finding);
        }
        return findings;
    }

    // file(line,col): warning CODE: message [project]   or   project : error CODE: message [project]
    [GeneratedRegex(@"^(?<file>.+?)(?:\((?<line>\d+)(?:,\d+)*\))?\s*:\s*(?<level>warning|error)\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.*?)(?:\s+\[(?<project>[^\]]+)\])?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex Line();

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
            if (Child(document.RootElement, "runs") is not { ValueKind: JsonValueKind.Array } runs || runs.GetArrayLength() == 0)
                throw new InspectionException("invalid-artifact", "InspectCode's report contains no SARIF run.");
            List<EngineFinding> findings = [];
            var toolName = "";
            foreach (var run in runs.EnumerateArray())
            {
                if (Child(run, "results") is not { ValueKind: JsonValueKind.Array } results)
                    throw new InspectionException("invalid-artifact", "InspectCode's report contains a run without results.");
                if (Items(Child(run, "invocations")).Any(invocation => Child(invocation, "executionSuccessful") is { ValueKind: JsonValueKind.False }))
                    throw new InspectionException("inspection-failed", "InspectCode's report records an unsuccessful run.");
                var driver = Child(Child(run, "tool"), "driver");
                if (toolName.Length == 0) toolName = Text(Child(driver, "fullName"));
                Dictionary<string, string> bases = new(StringComparer.Ordinal);
                if (Child(run, "originalUriBaseIds") is { ValueKind: JsonValueKind.Object } baseIds)
                    foreach (var item in baseIds.EnumerateObject())
                        bases[item.Name] = LocalPath(Text(Child(item.Value, "uri")));
                Dictionary<string, (string Help, string Category, string Level)> rules = new(StringComparer.Ordinal);
                foreach (var rule in Items(Child(driver, "rules")))
                {
                    // A rule can belong to one category per language; keep the C# one when there is one.
                    var categories = Items(Child(rule, "relationships"))
                        .Select(relationship => Text(Child(Child(relationship, "target"), "id")))
                        .Where(category => category.Length != 0).ToArray();
                    var category = categories.FirstOrDefault(c => c.StartsWith("CSHARP.", StringComparison.Ordinal))
                        ?? categories.FirstOrDefault() ?? "";
                    rules[Text(Child(rule, "id"))] = (Text(Child(rule, "helpUri")), category,
                        Text(Child(Child(rule, "defaultConfiguration"), "level")));
                }
                foreach (var result in results.EnumerateArray())
                {
                    var ruleId = Text(Child(result, "ruleId"));
                    var (kind, code) = DiagnosticSources.RiderKind(ruleId);
                    (string Help, string Category, string Level) rule = rules.GetValueOrDefault(ruleId, ("", "", ""));
                    // Rider names six compiler warnings as inspections of its own, such as UnusedVariable.Compiler
                    // for CS0168 (jb 2026.3.1); their help page is the compiler's page for the diagnostic.
                    if (kind == "inspection" && rule.Category.EndsWith(".CompilerWarnings", StringComparison.Ordinal)
                        && CompilerPage().Match(rule.Help) is { Success: true } page)
                        (kind, code) = ("compiler", "CS" + page.Groups[1].Value);
                    var location = Child(Items(Child(result, "locations")).FirstOrDefault(), "physicalLocation");
                    var artifact = Child(location, "artifactLocation");
                    var uri = Uri.UnescapeDataString(Text(Child(artifact, "uri")));
                    var path = "";
                    if (uri.Length != 0)
                    {
                        var baseDirectory = bases.TryGetValue(Text(Child(artifact, "uriBaseId")), out var known) && known.Length != 0 ? known : root;
                        path = DiagnosticSources.Relative(uri, root, baseDirectory);
                    }
                    findings.Add(new EngineFinding(Level(result, rule.Level), code, path,
                        Child(Child(location, "region"), "startLine") is { ValueKind: JsonValueKind.Number } line && line.TryGetInt32(out var number) ? number : 0,
                        Text(Child(Child(result, "message"), "text")))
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
        if (Text(Child(result, "level")) is { Length: not 0 } level) return level;
        if (Text(Child(result, "kind")) is { Length: not 0 } kind && kind != "fail") return "none";
        return ruleDefault.Length == 0 ? "warning" : ruleDefault;
    }

    [GeneratedRegex(@"^https://learn\.microsoft\.com/[^?#]*/cs(\d{4})/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CompilerPage();

    private static string LocalPath(string uri)
        => Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile ? parsed.LocalPath : Uri.UnescapeDataString(uri);

    private static JsonElement? Child(JsonElement? element, string name)
        => element is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var child) ? child : null;

    private static IEnumerable<JsonElement> Items(JsonElement? element)
        => element is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray().ToArray() : [];

    private static string Text(JsonElement? element)
        => element is { ValueKind: JsonValueKind.String } value ? value.GetString() ?? "" : "";
}
