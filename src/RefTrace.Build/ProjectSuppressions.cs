using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace RefTrace.Build;

// A rule file's key that decides a severity, with its section and folder for the files it applies to.
// Level is the file's global_level: what a global file sets wins over a lower level's (Roslyn's default is 100
// for a file named .globalconfig, 0 for another).
public sealed record RuleKey(string File, int Line, string Section, string Key, string Id, string Value, bool Global)
{
    public int Level { get; init; }
    public KeyKind Kind { get; init; }
}

// A diagnostic's or inspection's own severity key, a key for many rules at once, a code-style option with a
// severity, or generated_code.
public enum KeyKind { Rule, Bulk, CodeStyle, Generated }

// The suppressions a repository writes outside its C# files: an ID in a NoWarn property, a key in its own
// .editorconfig or .globalconfig that sets a rule lower than the shared rule set does, and a line that an
// accepted-warnings.json accepts.
public static partial class ProjectSuppressions
{
    public const string NoWarn = "nowarn";
    // MSBuildWarningsAsMessages, and NoWarn on one item such as a PackageReference.
    public const string MsBuild = "msbuild";
    public const string EditorConfig = "editorconfig";
    public const string Accepted = "accepted";
    public const string AcceptedFile = "accepted-warnings.json";

    // NoWarn, and each property whose IDs it takes up, as SharedNoWarn in <NoWarn>$(NoWarn);$(SharedNoWarn)</NoWarn>,
    // whichever of the files sets it.
    public static IReadOnlySet<string> NoWarnProperties(IEnumerable<string> files)
    {
        var values = files.SelectMany(static file => SolutionFolder.TryLoadXml(file)?.Descendants() ?? []).Where(IsProperty)
            .ToLookup(static element => element.Name.LocalName, static element => element.Value, StringComparer.OrdinalIgnoreCase);
        HashSet<string> found = [with(StringComparer.OrdinalIgnoreCase)];
        Stack<string> pending = new(["NoWarn"]);
        while (pending.TryPop(out var name))
            if (found.Add(name))
                foreach (var property in values[name].SelectMany(NoWarnIds.Properties)) pending.Push(property);
        return found;
    }

    private static bool IsProperty(XElement element) => element.Parent?.Name.LocalName.Equals("PropertyGroup", StringComparison.OrdinalIgnoreCase) == true;

    // Each ID that a NoWarn property of an MSBuild file names, at the line of its element. The annotation is the
    // XML comment directly above the element, or one that follows it on its last line. Text, when given, is what the
    // file held at another commit; properties are the ones that count as NoWarn.
    public static IEnumerable<Suppression> NoWarnEntries(string file, string root, string? text = null, IReadOnlySet<string>? properties = null)
    {
        XDocument document;
        try
        {
            using Stream stream = text is null ? File.OpenRead(file) : new MemoryStream(Encoding.UTF8.GetBytes(text));
            document = SolutionFolder.LoadXml(stream, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException) { yield break; }
        var shown = SolutionFolder.Shown(file, root);
        var project = SolutionFolder.IsProject(file);
        foreach (var element in document.Descendants().Where(element => IsProperty(element)
                     && (properties?.Contains(element.Name.LocalName) ?? element.Name.LocalName.Equals("NoWarn", StringComparison.OrdinalIgnoreCase))))
        {
            var line = ((IXmlLineInfo)element).LineNumber;
            var annotation = CommentAbove(element) ?? CommentAfter(element);
            foreach (var id in NoWarnIds.Normalized(element.Value, project ? file : ".cs").Distinct(StringComparer.Ordinal))
                yield return new(NoWarn, shown, line, id, $"<{element.Name.LocalName}> {id}")
                {
                    Annotation = annotation, InProjectFile = project, Indirect = !element.Name.LocalName.Equals("NoWarn", StringComparison.OrdinalIgnoreCase)
                };
        }
        // MSBuild turns the IDs of MSBuildWarningsAsMessages into messages while it evaluates the project, and NuGet
        // leaves out the IDs of an item's NoWarn for that package during restore: no build RefTrace runs can see either.
        foreach (var element in document.Descendants().Where(element => IsProperty(element)
                     && element.Name.LocalName.Equals("MSBuildWarningsAsMessages", StringComparison.OrdinalIgnoreCase)))
        {
            var annotation = CommentAbove(element) ?? CommentAfter(element);
            foreach (var id in NoWarnIds.Normalized(element.Value, project ? file : ".cs").Distinct(StringComparer.Ordinal))
                yield return new(MsBuild, shown, ((IXmlLineInfo)element).LineNumber, id, $"<MSBuildWarningsAsMessages> {id}")
                {
                    Annotation = annotation, InProjectFile = project, Unmeasurable = "MSBuild turns these into messages while it reads the project, before a build reports them"
                };
        }
        foreach (var item in document.Descendants().Where(element =>
                     element.Parent?.Name.LocalName.Equals("ItemGroup", StringComparison.OrdinalIgnoreCase) == true))
        {
            var value = item.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName.Equals("NoWarn", StringComparison.OrdinalIgnoreCase))?.Value
                ?? item.Elements().FirstOrDefault(child => child.Name.LocalName.Equals("NoWarn", StringComparison.OrdinalIgnoreCase))?.Value;
            if (value is null) continue;
            var annotation = CommentAbove(item) ?? CommentAfter(item);
            var name = item.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName.Equals("Include", StringComparison.OrdinalIgnoreCase))?.Value
                ?? item.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName.Equals("Update", StringComparison.OrdinalIgnoreCase))?.Value
                ?? "";
            foreach (var id in NoWarnIds.Normalized(value, project ? file : ".cs").Distinct(StringComparer.Ordinal))
                yield return new(MsBuild, shown, ((IXmlLineInfo)item).LineNumber, id, $"<{item.Name.LocalName} {name}> NoWarn {id}")
                {
                    Annotation = annotation, InProjectFile = project, Unmeasurable = "NoWarn on one item leaves its warnings out for that item only, which no build RefTrace runs tells apart"
                };
        }
    }

    private static string? CommentAbove(XElement element)
    {
        List<string> comments = [];
        for (var node = element.PreviousNode; node is not null; node = node.PreviousNode)
        {
            if (node is XComment comment)
            {
                // A comment after an element on that element's line belongs to that element.
                var before = comment.PreviousNode is XText { Value: var gap } && !gap.Contains('\n', StringComparison.Ordinal) ? comment.PreviousNode.PreviousNode : comment.PreviousNode;
                if (before is XElement) break;
                comments.Insert(0, comment.Value.Trim());
            }
            else if (node is not XText text || text.Value.Count(character => character == '\n') > 1 || !string.IsNullOrWhiteSpace(text.Value)) break;
        }
        return comments.Count == 0 ? null : string.Join('\n', comments);
    }

    private static string? CommentAfter(XElement element)
    {
        var end = ((IXmlLineInfo)element).LineNumber + element.ToString(SaveOptions.DisableFormatting).Count(character => character == '\n');
        for (var node = element.NextNode; node is not null; node = node.NextNode)
        {
            if (node is XComment comment) return ((IXmlLineInfo)comment).LineNumber == end ? comment.Value.Trim() : null;
            if (node is not XText text || text.Value.Contains('\n', StringComparison.Ordinal)) return null;
        }
        return null;
    }

    // The keys of an .editorconfig or .globalconfig that decide a severity: dotnet_diagnostic.<ID>.severity and
    // Rider's resharper_<inspection>_highlighting. A file with is_global = true applies to every file of the
    // projects that read it, whatever its sections say.
    public static IReadOnlyList<RuleKey> Keys(string file, string? text = null)
    {
        string[] lines;
        if (text is not null)
        {
            if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
            lines = text.ReplaceLineEndings("\n").Split('\n');
        }
        else
            try { lines = File.ReadAllLines(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
        List<RuleKey> keys = [];
        var section = "";
        var global = Path.GetFileName(file).Equals(".globalconfig", StringComparison.OrdinalIgnoreCase);
        var level = global ? 100 : 0;
        foreach (var (index, raw) in lines.Index())
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                section = line[1..^1];
                continue;
            }
            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals < 0) continue;
            var key = line[..equals].Trim().ToLowerInvariant();
            var value = StripInlineComment(line[(equals + 1)..].Trim()).ToLowerInvariant();
            if (key == "is_global" && section.Length == 0) global = value == "true";
            if (key == "global_level" && section.Length == 0 && int.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var number)) level = number;
            if (Severity().Match(key) is { Success: true } diagnostic)
                keys.Add(new(file, index + 1, section, key, diagnostic.Groups["id"].Value.ToUpperInvariant(), value, global));
            else if (Highlighting().Match(key) is { Success: true } inspection)
                keys.Add(new(file, index + 1, section, key, inspection.Groups["id"].Value, value, global));
            // dotnet_analyzer_diagnostic.severity and .category-<category>.severity set many rules at once, a code-style
            // option's `:<severity>` sets its rule, and generated_code = true keeps analyzers out of the files.
            else if (Bulk().Match(key) is { Success: true } bulk)
                keys.Add(new(file, index + 1, section, key, bulk.Groups["category"].Success ? "category-" + bulk.Groups["category"].Value : "*", value, global) { Kind = KeyKind.Bulk });
            else if (key == "generated_code" && value == "true")
                keys.Add(new(file, index + 1, section, key, "generated_code", "none", global) { Kind = KeyKind.Generated });
            else if (value.LastIndexOf(':') is var colon and > 0 && Rank(value[(colon + 1)..].Trim()) is not null && !key.StartsWith("dotnet_diagnostic.", StringComparison.Ordinal))
                keys.Add(new(file, index + 1, section, key, key, value[(colon + 1)..].Trim(), global) { Kind = KeyKind.CodeStyle });
        }
        return [.. keys.Select(key => key with { Global = global, Level = level })];
    }

    // A global rule file (is_global = true, or a file named .globalconfig): the shared rule set's files are such
    // files, and an .editorconfig above the solution, such as one in the home folder, is the machine's.
    public static bool IsGlobal(string file)
        => Preamble(file, "is_global") is { } value ? IsTrue(value) : Path.GetFileName(file).Equals(".globalconfig", StringComparison.OrdinalIgnoreCase);

    // An .editorconfig with root = true: the compiler doesn't look at the ones in the folders above it. A global one has no such key.
    public static bool IsRoot(string file) => !IsGlobal(file) && Preamble(file, "root") is { } value && IsTrue(value);

    private static bool IsTrue(string value) => value.Equals("true", StringComparison.OrdinalIgnoreCase);

    // What a rule file sets a key to above its first section; the last one counts.
    private static string? Preamble(string file, string key)
    {
        string? value = null;
        try
        {
            foreach (var raw in File.ReadLines(file))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] is '#' or ';') continue;
                if (line.StartsWith('[')) break;
                var equals = line.IndexOf('=', StringComparison.Ordinal);
                if (equals < 0) continue;
                if (line[..equals].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) value = StripInlineComment(line[(equals + 1)..].Trim());
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return value;
    }

    // A comment after a value, preceded by a space or tab (`none # reason` or `none\t; reason`), is no part of it.
    private static string StripInlineComment(string value)
    {
        for (var i = 1; i < value.Length; i++)
            if (value[i] is '#' or ';' && value[i - 1] is ' ' or '\t')
                return value[..i].TrimEnd();
        return value;
    }

    // Each key of the repository's own rule files that sets a rule lower than the shared rule set, the files that
    // reach the build from outside the repository (ANcpLua.NET.Sdk's Config/*.editorconfig, for one). Where the set
    // does not decide a key of an .editorconfig section, a diagnostic's default level from the compiler's log
    // (Defaults: ID to error, warning, note or none) stands in for it; where nothing tells the default, a key that
    // turns its rule off (none, silent, do_not_show, hint) counts, and so does generated_code = true. A global rule
    // file of the repository (is_global = true) is a rule set of its own, as the Default.editorconfig that
    // ANcpLua.Analyzers ships for its rules: its keys count only where the shared set decides them higher.
    public static IEnumerable<Suppression> Lowered(IEnumerable<string> ownFiles, IEnumerable<string> setFiles, string root,
        IReadOnlyDictionary<string, string>? defaults = null)
    {
        // The set's files are global ones; an .editorconfig above the solution, such as one in the home folder, is
        // the machine's and no part of it. Where two of them set a key, the higher global_level wins.
        Dictionary<string, (string Value, int Level)> set = new(StringComparer.Ordinal);
        foreach (var key in setFiles.Order(StringComparer.Ordinal).SelectMany(file => Keys(file)).Where(key => key.Global)
                     .OrderByDescending(key => key.Level))
            set.TryAdd(key.Key, (key.Value, key.Level));
        foreach (var file in ownFiles)
        {
            string text;
            try { text = File.ReadAllText(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            var lines = text.ReplaceLineEndings("\n").Split('\n');
            foreach (var key in Keys(file, text))
            {
                if (Rank(key.Value) is not { } own) continue;
                string? setValue = set.TryGetValue(key.Key, out var decided) ? decided.Value : null;
                if (setValue is null && key.Global) continue;
                // A global key of the repository that the set sets at a higher global_level has no effect.
                if (setValue is not null && key.Global && key.Level < decided.Level) continue;
                int? reference = setValue is not null ? Rank(setValue)
                    : key.Kind == KeyKind.Rule && defaults?.GetValueOrDefault(key.Id) is { } level ? Rank(level == "note" ? "suggestion" : level)
                    : key.Kind == KeyKind.Rule && IsCompilerWarning(key.Id) ? Rank("warning")
                    : null;
                // Known: lower than the set or the default, and the default a warning or an error when the set is silent.
                if (reference is { } known ? own >= known || (setValue is null && known < 3) : own > 1 && key.Kind != KeyKind.Generated) continue;
                yield return new(EditorConfig, SolutionFolder.Shown(file, root), key.Line, key.Id, lines[key.Line - 1].Trim())
                {
                    Annotation = CommentsAbove(lines, key.Line), Section = key.Section, Value = key.Value,
                    SetValue = setValue, GlobalConfig = key.Global,
                    Unmeasurable = key.Kind switch
                    {
                        KeyKind.Bulk => "a key for many rules at once, whose findings RefTrace does not attribute yet",
                        KeyKind.CodeStyle => "a code-style option's severity, whose rule ID the key does not name",
                        KeyKind.Generated => "generated_code keeps analyzers out of the files, which no run RefTrace makes lets in",
                        _ => null
                    }
                };
            }
        }
    }

    // The log lists every rule of an analyzer, and one of the compiler's own only where it found something. All of those are
    // warnings or errors, but for these six (ErrorFacts.GetSeverity of Roslyn 5.12.0, SDK 11.0.101).
    private static bool IsCompilerWarning(string id)
        => id.StartsWith("CS", StringComparison.Ordinal) && id.Length > 2 && !id.AsSpan(2).ContainsAnyExceptInRange('0', '9')
           && id is not ("CS8019" or "CS8020" or "CS8040" or "CS8933" or "CS9236" or "CS9337");

    // A severity's place in the order none < silent < suggestion < warning < error, for the compiler's keys and for
    // Rider's; null for default or anything unknown.
    public static int? Rank(string value) => value switch
    {
        "none" or "do_not_show" => 0,
        "silent" or "hidden" or "refactoring" or "hint" => 1,
        "suggestion" or "info" => 2,
        "warning" => 3,
        "error" => 4,
        _ => null
    };

    // Whether a key of a rule file applies to a file, both relative to the solution folder: a global key everywhere,
    // an .editorconfig section by its glob, relative to the file's folder.
    public static bool AppliesTo(Suppression key, string path)
    {
        if (key.GlobalConfig) return true;
        var folder = Path.GetDirectoryName(key.Path)?.Replace('\\', '/') ?? "";
        if (folder.Length != 0 && !path.StartsWith(folder + "/", StringComparison.Ordinal)) return false;
        var relative = folder.Length == 0 ? path : path[(folder.Length + 1)..];
        return Glob(key.Section ?? "").IsMatch(relative);
    }

    // The `#` or `;` comment lines directly above a rule key in an .editorconfig or .globalconfig file.
    internal static string? CommentsAbove(string[] lines, int line)
    {
        List<string> comments = [];
        for (var previous = line - 2; previous >= 0; previous--)
        {
            var text = lines[previous].Trim();
            if (text.Length == 0 || text[0] is not ('#' or ';')) break;
            comments.Insert(0, text[1..].Trim());
        }
        return comments.Count == 0 ? null : string.Join('\n', comments);
    }

    private const int MaxCachedGlobs = 1024;
    private static readonly ConcurrentDictionary<string, Regex> GlobCache = new(StringComparer.Ordinal);

    // An .editorconfig section as a regular expression: * and ? stay within a folder, ** crosses them, {a,b} is
    // a choice, and a glob without a slash matches a file of that name in any folder.
    public static Regex Glob(string section)
    {
        if (GlobCache.TryGetValue(section, out var cached)) return cached;
        var built = BuildGlob(section);
        if (GlobCache.Count < MaxCachedGlobs) GlobCache.TryAdd(section, built);
        return built;
    }

    private static Regex BuildGlob(string section)
    {
        StringBuilder pattern = new("^");
        var anchored = section.Contains('/', StringComparison.Ordinal);
        if (!anchored) pattern.Append("(?:.*/)?");
        pattern.Append(GlobPattern(section.StartsWith('/') ? section[1..] : section));
        return new(pattern.Append('$').ToString(), RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    }

    private static string GlobPattern(string glob)
    {
        StringBuilder pattern = new();
        for (var index = 0; index < glob.Length; index++)
        {
            var character = glob[index];
            switch (character)
            {
                case '\\' when index + 1 < glob.Length:
                    pattern.Append(Regex.Escape(glob[++index].ToString()));
                    break;
                case '*' when index + 1 < glob.Length && glob[index + 1] == '*':
                    if (index + 2 < glob.Length && glob[index + 2] == '/')
                    {
                        pattern.Append("(?:.*/)?");
                        index += 2;
                    }
                    else
                    {
                        pattern.Append(".*");
                        index++;
                    }
                    break;
                case '*':
                    pattern.Append("[^/]*");
                    break;
                case '?':
                    pattern.Append("[^/]");
                    break;
                case '{':
                    var (close, alternatives) = ReadBraceAlternatives(glob, index);
                    if (close < 0) goto default;
                    pattern.Append("(?:").Append(string.Join('|', alternatives.Select(GlobPattern))).Append(')');
                    index = close;
                    break;
                case '[':
                    var start = index + 1;
                    var negated = start < glob.Length && glob[start] == '!';
                    var searchFrom = negated ? start + 1 : start;
                    // A literal ']' immediately after '[' or '[!' does not close the class.
                    var end = searchFrom + 1 < glob.Length ? glob.IndexOf(']', searchFrom + 1) : -1;
                    if (end < 0) goto default;
                    var set = glob[searchFrom..end];
                    pattern.Append('[');
                    if (negated) pattern.Append('^');
                    for (var k = 0; k < set.Length; k++)
                    {
                        if (k + 2 < set.Length && set[k + 1] == '-' && set[k] <= set[k + 2])
                        {
                            AppendCharClassLiteral(pattern, set[k]);
                            pattern.Append('-');
                            AppendCharClassLiteral(pattern, set[k + 2]);
                            k += 2;
                        }
                        else
                        {
                            AppendCharClassLiteral(pattern, set[k]);
                        }
                    }
                    pattern.Append(']');
                    index = end;
                    break;
                default:
                    pattern.Append(Regex.Escape(character.ToString()));
                    break;
            }
        }
        return pattern.ToString();
    }

    private static void AppendCharClassLiteral(StringBuilder pattern, char c)
    {
        if (c is '\\' or '[' or ']' or '^' or '-') pattern.Append('\\');
        pattern.Append(c);
    }

    private static (int Close, List<string> Alternatives) ReadBraceAlternatives(string glob, int open)
    {
        List<string> parts = [];
        var depth = 1;
        var partStart = open + 1;
        for (var i = open + 1; i < glob.Length; i++)
        {
            if (glob[i] == '\\' && i + 1 < glob.Length) { i++; continue; }
            if (glob[i] == '{') depth++;
            else if (glob[i] == '}')
            {
                if (--depth == 0)
                {
                    parts.Add(glob[partStart..i]);
                    return (i, parts);
                }
            }
            else if (glob[i] == ',' && depth == 1)
            {
                parts.Add(glob[partStart..i]);
                partStart = i + 1;
            }
        }
        return (-1, parts);
    }

    // Rider's key names an inspection in snake case, its report in Pascal case with dots: both reduce to the same
    // letters and digits.
    public static string InspectionKey(string id) => new([.. id.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    // The lines that an accepted-warnings.json accepts: a JSON object whose `accepted` array has objects with a
    // `code`, and optionally the `package` and `version` the line is bound to and a `reason`. nami keeps one in
    // eng/accepted-warnings.json for lines of its gate that no change to its code removes (RefTrace PRD R13).
    public static IEnumerable<Suppression> AcceptedLines(string file, string root, string? text = null)
    {
        byte[] bytes;
        if (text is not null) bytes = Encoding.UTF8.GetBytes(text);
        else
            try { bytes = File.ReadAllBytes(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { yield break; }
        // A byte-order mark, which the reader below does not skip, counts for no line.
        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) bytes = bytes[3..];
        List<int> lines = [];
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && reader.ValueTextEquals("accepted"))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) break;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        lines.Add(1 + bytes.AsSpan(0, (int)reader.TokenStartIndex).Count((byte)'\n'));
                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
                    }
                    break;
                }
            }
        }
        catch (JsonException) { yield break; }
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("accepted", out var accepted)
            || accepted.ValueKind != JsonValueKind.Array)
            yield break;
        var shown = SolutionFolder.Shown(file, root);
        foreach (var (index, entry) in accepted.EnumerateArray().Index())
        {
            if (SolutionFolder.Text(entry, "code") is not { Length: not 0 } code) continue;
            var package = SolutionFolder.Text(entry, "package");
            var version = SolutionFolder.Text(entry, "version");
            var assembly = SolutionFolder.Text(entry, "assembly");
            yield return new(Accepted, shown, index < lines.Count ? lines[index] : 1, code.ToUpperInvariant(),
                $"accepted {code}{(assembly is null ? "" : " in " + assembly)}{(package is null ? "" : $" of {package} {version}")}")
            {
                Annotation = SolutionFolder.Text(entry, "reason"), Package = package, Version = version
            };
        }
    }

    [GeneratedRegex(@"^dotnet_diagnostic\.(?<id>[^.\s]+)\.severity$", RegexOptions.CultureInvariant)]
    private static partial Regex Severity();

    [GeneratedRegex(@"^resharper_(?<id>\w+)_highlighting$", RegexOptions.CultureInvariant)]
    private static partial Regex Highlighting();

    [GeneratedRegex(@"^dotnet_analyzer_diagnostic(?:\.category-(?<category>[^.\s]+))?\.severity$", RegexOptions.CultureInvariant)]
    private static partial Regex Bulk();
}
