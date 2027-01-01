using System.Text.Json;
using System.Text.RegularExpressions;
using RefTrace.Core;

namespace RefTrace.Build;

// A diagnostic of the compiler's SARIF log. SuppressionType is what the compiler names as having suppressed it
// ("Pragma Directive", "SuppressMessageAttribute"), Justification the attribute's; both null for one it reported.
internal sealed record CompilerResult(string Code, string Level, string? File, int Line, string Message, string? SuppressionType, string? Justification);

// Which suppression silenced which finding. A finding goes to the suppression that silenced it in the build as the
// repository has it: NoWarn first, which keeps an ID from the compiler before a #pragma or an attribute is read;
// a lowered rule key in the copy; else the #pragma or attribute that the compiler names. Where several attributes
// can have silenced it, each is credited, so that no suppression is called dead for a finding it may have silenced.
internal sealed partial class Attribution
{
    private readonly Dictionary<Suppression, HashSet<SilencedFinding>> _silenced = [];
    private readonly HashSet<Suppression> _uncertain = [];
    private readonly Dictionary<string, List<Suppression>> _pragmas = new(SolutionFolder.PathComparer);
    private readonly Dictionary<string, List<Suppression>> _comments = new(SolutionFolder.PathComparer);
    private readonly Dictionary<string, List<Suppression>> _attributes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Suppression>> _noWarn = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Suppression>> _loweredRules = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Suppression>> _loweredInspections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TypeSpan>> _typesByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TypeSpan>> _typesByPath = new(SolutionFolder.PathComparer);

    public Attribution(IEnumerable<Suppression> suppressions, IEnumerable<TypeSpan> types)
    {
        foreach (var suppression in suppressions)
        {
            var (index, key) = suppression.Form switch
            {
                SourceSuppressions.Pragma => (_pragmas, suppression.Path),
                SourceSuppressions.ReSharper => (_comments, suppression.Path),
                SourceSuppressions.Attribute => (_attributes, suppression.Id),
                ProjectSuppressions.NoWarn => (_noWarn, suppression.Id),
                ProjectSuppressions.EditorConfig when suppression.Text.StartsWith("resharper_", StringComparison.OrdinalIgnoreCase)
                    => (_loweredInspections, ProjectSuppressions.InspectionKey(suppression.Id)),
                ProjectSuppressions.EditorConfig => (_loweredRules, suppression.Id),
                _ => (null, "")
            };
            if (index is null) continue;
            if (!index.TryGetValue(key, out var list)) index[key] = list = [];
            list.Add(suppression);
        }
        foreach (var type in types)
        {
            if (!_typesByName.TryGetValue(type.Name, out var named)) _typesByName[type.Name] = named = [];
            named.Add(type);
            if (!_typesByPath.TryGetValue(type.Path, out var placed)) _typesByPath[type.Path] = placed = [];
            placed.Add(type);
        }
    }

    // Findings that the compiler names as suppressed by a #pragma or an attribute that none read here covers, with
    // the form the compiler names; they fail the gate, so that no suppression slips by unread.
    public List<(SilencedFinding Finding, string Form)> Unmatched { get; } = [];
    // Findings that an analyzer package's DiagnosticSuppressor silenced, with the suppressor's ID: no file of the
    // repository writes them.
    public List<(SilencedFinding Finding, string Suppressor)> Suppressed { get; } = [];

    // A suppression of the form and ID of an unmatched finding, which may be the one that silenced it: in that finding's
    // file for a #pragma, anywhere for an attribute, whose reach a Target or a partial type can widen.
    public bool IsUncertain(Suppression suppression) => _uncertain.Contains(suppression);

    public IReadOnlyList<SilencedFinding> Silenced(Suppression suppression)
        => _silenced.TryGetValue(suppression, out var found)
            ? [.. found.OrderBy(finding => finding.Path, StringComparer.Ordinal).ThenBy(finding => finding.Line).ThenBy(finding => finding.Code, StringComparer.Ordinal)]
            : [];

    private void Credit(IEnumerable<Suppression> suppressions, SilencedFinding finding)
    {
        foreach (var suppression in suppressions)
        {
            if (!_silenced.TryGetValue(suppression, out var found)) _silenced[suppression] = found = [];
            found.Add(finding);
        }
    }

    // The measuring build of the repository as it is.
    public void FromBuild(SuppressionsInspector.BuildMeasurement measured, string root)
    {
        foreach (var record in measured.Records)
        {
            var project = SolutionFolder.Shown(record.Project, root);
            foreach (var result in record.Results)
            {
                if (result.Level is not ("warning" or "error")) continue;
                var path = result.File is null ? DiagnosticSources.Within(record.Project, root) : DiagnosticSources.Within(result.File, root);
                // Generated code lies with the build's output, and a linked file somewhere else. NoWarn reaches both, and
                // whoever deletes it has the warning, so it counts for the project.
                SilencedFinding finding = new(result.Code, path ?? project, path is null ? 0 : result.Line, result.Level, result.Message, "build");
                if (record.NoWarn.Contains(result.Code))
                {
                    Credit(NoWarnFor(result.Code, project), finding);
                    continue;
                }
                if (path is null || result.SuppressionType is null) continue;
                if (result.SuppressionType.StartsWith("DiagnosticSuppressor", StringComparison.Ordinal))
                {
                    var id = Suppressor().Match(result.SuppressionType) is { Success: true } named ? named.Groups["id"].Value : "?";
                    if (!Suppressed.Contains((finding, id))) Suppressed.Add((finding, id));
                    continue;
                }
                // A suppression of another kind, or one the log does not name, is unmatched as well.
                var candidates = result.SuppressionType switch
                {
                    "Pragma Directive" => PragmaFor(path, result.Line, result.Code),
                    "SuppressMessageAttribute" => AttributesFor(path, result.Line, result.Code, result.Justification),
                    _ => []
                };
                if (candidates.Count == 0)
                {
                    var form = result.SuppressionType switch { "Pragma Directive" => "#pragma", "SuppressMessageAttribute" => "[SuppressMessage]", _ => "suppression" };
                    if (!Unmatched.Contains((finding, form))) Unmatched.Add((finding, form));
                    var alike = result.SuppressionType == "Pragma Directive"
                        ? _pragmas.GetValueOrDefault(path, []).Where(pragma => pragma.Id == result.Code || pragma.Id == "*")
                        : _attributes.GetValueOrDefault(result.Code, []);
                    _uncertain.UnionWith(alike);
                }
                Credit(candidates, finding);
            }
        }
        // What MSBuild and NuGet raise has no compiler log; the build's logger has it. Its findings in C# files are
        // the compiler's, which the logs above hold.
        foreach (var logged in measured.Logged)
        {
            if (logged.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || logged.Code.Length == 0) continue;
            var project = Path.IsPathRooted(logged.Project)
                ? SolutionFolder.Shown(logged.Project, root)
                : DiagnosticSources.Relative(logged.Project, root);
            if (!measured.Records.Any(record => string.Equals(SolutionFolder.Shown(record.Project, root), project, SolutionFolder.PathComparison) && record.NoWarn.Contains(logged.Code))) continue;
            Credit(NoWarnFor(logged.Code, project), new(logged.Code, logged.Path, logged.Line, logged.Level, logged.Message, "build"));
        }
    }

    // The copy's build, with every lowered rule key commented out: what the compiler reports there under a lowered
    // ID, in a file the key applies to, the key silenced. NoWarn keeps its IDs, as in the repository's build.
    public void FromCopy(SuppressionsInspector.BuildMeasurement copied, string copyRoot)
    {
        foreach (var record in copied.Records)
            foreach (var result in record.Results)
            {
                if (result.SuppressionType is not null || result.Level is not ("warning" or "error")
                    || record.NoWarn.Contains(result.Code) || !_loweredRules.TryGetValue(result.Code, out var keys))
                    continue;
                var path = result.File is null ? DiagnosticSources.Within(record.Project, copyRoot) : DiagnosticSources.Within(result.File, copyRoot);
                if (path is null) continue;
                Credit(keys.Where(key => ProjectSuppressions.AppliesTo(key, path)), new(result.Code, path, result.Line, result.Level, result.Message, "build"));
            }
    }

    // jb in the copy, with every ReSharper comment and lowered Rider key commented out. Only Rider's own
    // inspections count: a ReSharper comment does not reach the compiler, so the build reports its diagnostics,
    // and jb's copies of them (UnusedVariable.Compiler for CS0168, for one), whatever the comment says; and
    // `disable All` left jb's report of compiler and analyzer diagnostics as it was (jb 2026.3.1, 2026-12-11).
    public void FromRider(IEnumerable<EngineFinding> findings)
    {
        foreach (var finding in findings)
        {
            if (finding.RiderKind != "inspection" || finding.Level is not ("warning" or "error") || finding.Path.Length == 0) continue;
            SilencedFinding silenced = new(finding.Code, finding.Path, finding.Line, finding.Level, finding.Message, "rider");
            if (_loweredInspections.TryGetValue(ProjectSuppressions.InspectionKey(finding.Code), out var keys)
                && keys.Where(key => ProjectSuppressions.AppliesTo(key, finding.Path)).ToArray() is { Length: not 0 } applying)
            {
                Credit(applying, silenced);
                continue;
            }
            if (!_comments.TryGetValue(finding.Path, out var comments)) continue;
            var named = comments.Where(comment => comment.Id.Equals(finding.Code, StringComparison.OrdinalIgnoreCase)
                || comment.Id.Equals("All", StringComparison.OrdinalIgnoreCase)).ToArray();
            var once = named.Where(comment => comment.Once && comment.Line < finding.Line && finding.Line <= comment.EndLine).ToArray();
            Credit(once.Length != 0 ? once
                : named.Where(comment => !comment.Once && comment.Line < finding.Line && finding.Line < comment.EndLine).OrderByDescending(comment => comment.Line).Take(1),
                silenced);
        }
    }

    private IEnumerable<Suppression> NoWarnFor(string code, string project)
        => _noWarn.TryGetValue(code, out var entries)
            ? entries.Where(entry => !entry.InProjectFile || string.Equals(entry.Path, project, SolutionFolder.PathComparison))
            : [];

    // The last #pragma before the line that disables the ID, or every ID, and that no restore has ended.
    private List<Suppression> PragmaFor(string path, int line, string code)
        => _pragmas.TryGetValue(path, out var pragmas)
            ? [.. pragmas.Where(pragma => (pragma.Id == code || pragma.Id == "*") && pragma.Line < line && line < pragma.EndLine)
                .OrderByDescending(pragma => pragma.Line).Take(1)]
            : [];

    // The attributes with the ID that cover the place: on a declaration around it, on another part of a partial
    // type around it, or an assembly attribute whose Target names it. When the compiler names a Justification,
    // the ones with that Justification.
    private List<Suppression> AttributesFor(string path, int line, string code, string? justification)
    {
        if (!_attributes.TryGetValue(code, out var attributes)) return [];
        var covering = attributes.Where(attribute => attribute.AssemblyLevel ? TargetCovers(attribute.Target, path, line)
            : (string.Equals(attribute.Path, path, SolutionFolder.PathComparison) && attribute.Line <= line && line <= attribute.EndLine)
              || (attribute.TypeName is { } type && TypeContains(type, path, line))).ToList();
        if (justification is not null && covering.Where(attribute => attribute.Justification == justification).ToList() is { Count: not 0 } same) return same;
        return covering;
    }

    private bool TypeContains(string name, string path, int line)
        => _typesByName.TryGetValue(name, out var spans)
            && spans.Any(span => string.Equals(span.Path, path, SolutionFolder.PathComparison) && span.Start <= line && line <= span.End);

    // A Target is a documentation ID such as ~M:Lib.Code.Run~System.Int32 or ~T:Lib.Code, or a name of the older
    // form Lib.Code.#Run(). It covers the place when a type it names, or the type of a member it names, or a
    // type in a namespace it names, contains the place; members are not told apart.
    private bool TargetCovers(string? target, string path, int line)
    {
        if (string.IsNullOrWhiteSpace(target)) return true;
        var text = target.Trim().TrimStart('~');
        var kind = text.Length > 1 && text[1] == ':' ? text[0] : '?';
        var name = kind == '?' ? text : text[2..];
        // The older form names a member after `.#`; a documentation ID writes an explicit interface member's name
        // with # in place of its dots, as in ~M:Lib.Code.System#IDisposable#Dispose.
        if (kind == '?' && name.IndexOf(".#", StringComparison.Ordinal) is var legacy and >= 0) (name, kind) = (name[..legacy], 'T');
        name = Arity().Replace(name.Split('(', '~')[0], "");
        var around = _typesByPath.TryGetValue(path, out var spans) ? spans.Where(span => span.Start <= line && line <= span.End).ToArray() : [];
        var member = name.IndexOf('#', StringComparison.Ordinal) is var hash and >= 0 ? name[..hash] : name;
        var type = kind is 'M' or 'P' or 'F' or 'E' && member.LastIndexOf('.') is var dot and > 0 ? member[..dot] : name;
        return around.Any(span => span.Name == type || span.Name.StartsWith(type + ".", StringComparison.Ordinal))
            || (kind == '?' && name.LastIndexOf('.') is var last and > 0 && around.Any(span => span.Name == name[..last]));
    }

    // The results of one compiler SARIF log (version 2.1), and the rules of the analyzers that ran, with their
    // default level: the compiler lists every descriptor of every analyzer it ran (AddAnalyzerDescriptorsAndExecutionTime
    // in Roslyn's SarifV2ErrorLogger), so an ID that no log lists was reported by no analyzer of the build.
    internal static (List<CompilerResult> Results, Dictionary<string, string> Rules) Read(string sarif)
    {
        Dictionary<string, string> rules = new(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(sarif)) return ([], rules);
        JsonDocument document;
        try { document = JsonDocument.Parse(File.ReadAllBytes(sarif)); }
        catch (JsonException error)
        {
            throw new InspectionException("invalid-artifact", "The compiler's SARIF log is no JSON: " + error.Message, sarif);
        }
        List<CompilerResult> results = [];
        using (document)
        {
            if (!document.RootElement.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array) return (results, rules);
            foreach (var run in runs.EnumerateArray())
            {
                if (run.TryGetProperty("tool", out var tool) && tool.TryGetProperty("driver", out var driver) && driver.TryGetProperty("rules", out var listed)
                    && listed.ValueKind == JsonValueKind.Array)
                    foreach (var rule in listed.EnumerateArray())
                        if (SolutionFolder.Text(rule, "id") is { Length: not 0 } id)
                            rules[id] = rule.TryGetProperty("defaultConfiguration", out var configuration) && SolutionFolder.Text(configuration, "level") is { } level ? level : "warning";
                if (!run.TryGetProperty("results", out var items) || items.ValueKind != JsonValueKind.Array) continue;
                foreach (var result in items.EnumerateArray())
                {
                    if (result.ValueKind != JsonValueKind.Object) continue;
                    string? file = null;
                    var line = 0;
                    if (result.TryGetProperty("locations", out var locations) && locations.ValueKind == JsonValueKind.Array && locations.GetArrayLength() != 0
                        && locations[0].ValueKind == JsonValueKind.Object
                        && locations[0].TryGetProperty("physicalLocation", out var physical) && physical.ValueKind == JsonValueKind.Object)
                    {
                        if (physical.TryGetProperty("artifactLocation", out var artifact) && SolutionFolder.Text(artifact, "uri") is { Length: not 0 } uri)
                            file = Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile ? parsed.LocalPath : Uri.UnescapeDataString(uri);
                        if (physical.TryGetProperty("region", out var region) && region.ValueKind == JsonValueKind.Object
                            && region.TryGetProperty("startLine", out var start) && start.TryGetInt32(out var number))
                            line = number;
                    }
                    var message = result.TryGetProperty("message", out var text) ? SolutionFolder.Text(text, "text") ?? "" : "";
                    var ruleId = (SolutionFolder.Text(result, "ruleId") ?? "").ToUpperInvariant();
                    var level = SolutionFolder.Text(result, "level")
                        ?? (SolutionFolder.Text(result, "kind") is { Length: not 0 } kind && kind != "fail" ? "none" : "warning");
                    if (result.TryGetProperty("suppressions", out var suppressions) && suppressions.ValueKind == JsonValueKind.Array && suppressions.GetArrayLength() != 0)
                    {
                        foreach (var entry in suppressions.EnumerateArray())
                        {
                            var justification = SolutionFolder.Text(entry, "justification");
                            var type = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("properties", out var properties)
                                ? SolutionFolder.Text(properties, "suppressionType") ?? ""
                                : "";
                            results.Add(new(ruleId, level, file, line, message, type, justification));
                        }
                    }
                    else
                    {
                        results.Add(new(ruleId, level, file, line, message, null, null));
                    }
                }
            }
        }
        return (results, rules);
    }

    [GeneratedRegex(@"`+\d+", RegexOptions.CultureInvariant)]
    private static partial Regex Arity();

    [GeneratedRegex(@"Suppression Id: (?<id>[^,}\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex Suppressor();
}
