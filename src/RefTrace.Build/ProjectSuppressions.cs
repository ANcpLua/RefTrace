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
}

// The suppressions a repository writes outside its C# files: an ID in a NoWarn property, a key in its own
// .editorconfig or .globalconfig that sets a rule lower than the shared rule set does, and a line that an
// accepted-warnings.json accepts.
public static partial class ProjectSuppressions
{
    public const string NoWarn = "nowarn";
    public const string EditorConfig = "editorconfig";
    public const string Accepted = "accepted";
    public const string AcceptedFile = "accepted-warnings.json";

    // Each ID that a NoWarn property of an MSBuild file names, at the line of its element. The annotation is the
    // XML comment directly above the element, or one that follows it on its last line.
    public static IEnumerable<Suppression> NoWarnEntries(string file, string root)
    {
        XDocument document;
        try
        {
            // From a stream: XmlReader reads a path as a URI, in which # and % have a meaning of their own.
            using var stream = File.OpenRead(file);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            document = XDocument.Load(reader, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException) { yield break; }
        var shown = SolutionFolder.Shown(file, root);
        var project = SolutionFolder.IsProject(file);
        foreach (var element in document.Descendants().Where(element => element.Name.LocalName == "NoWarn" && element.Parent?.Name.LocalName == "PropertyGroup"))
        {
            var line = ((IXmlLineInfo)element).LineNumber;
            var annotation = CommentAbove(element) ?? CommentAfter(element);
            foreach (var id in NoWarnIds.Normalized(element.Value, project ? file : ".cs").Distinct(StringComparer.Ordinal))
                yield return new(NoWarn, shown, line, id, $"<NoWarn> {id}") { Annotation = annotation, InProjectFile = project };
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
        var end = ((IXmlLineInfo)element).LineNumber + element.ToString().Count(character => character == '\n');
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
    public static IReadOnlyList<RuleKey> Keys(string file)
    {
        string[] lines;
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
            var value = line[(equals + 1)..].Trim().ToLowerInvariant();
            // A comment after the value, as `none # reason`, is no part of it.
            if (value.IndexOf(" #", StringComparison.Ordinal) is var hash and > 0) value = value[..hash].TrimEnd();
            if (value.IndexOf(" ;", StringComparison.Ordinal) is var semicolon and > 0) value = value[..semicolon].TrimEnd();
            if (key == "is_global" && section.Length == 0) global = value == "true";
            if (key == "global_level" && section.Length == 0 && int.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var number)) level = number;
            if (Severity().Match(key) is { Success: true } diagnostic)
                keys.Add(new(file, index + 1, section, key, diagnostic.Groups["id"].Value.ToUpperInvariant(), value, global));
            else if (Highlighting().Match(key) is { Success: true } inspection)
                keys.Add(new(file, index + 1, section, key, inspection.Groups["id"].Value, value, global));
        }
        return [.. keys.Select(key => key with { Global = global, Level = level })];
    }

    // A global rule file (is_global = true, or a file named .globalconfig): the shared rule set's files are such
    // files, and an .editorconfig above the solution, such as one in the home folder, is the machine's.
    public static bool IsGlobal(string file)
    {
        if (Path.GetFileName(file).Equals(".globalconfig", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            foreach (var raw in File.ReadLines(file))
            {
                var line = raw.Trim();
                if (line.StartsWith('[')) return false;
                if (line.Replace(" ", "", StringComparison.Ordinal).Equals("is_global=true", StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return false;
    }

    // Each key of the repository's own rule files that sets a rule lower than the shared rule set, the files that
    // reach the build from outside the repository (ANcpLua.NET.Sdk's Config/*.editorconfig, for one). A rule the
    // set does not decide has nothing to be lower than; a repository without such files has no key here.
    public static IEnumerable<Suppression> Lowered(IEnumerable<string> ownFiles, IEnumerable<string> setFiles, string root)
    {
        // The set's files are global ones; an .editorconfig above the solution, such as one in the home folder, is
        // the machine's and no part of it. Where two of them set a key, the higher global_level wins.
        Dictionary<string, string> set = new(StringComparer.Ordinal);
        foreach (var key in setFiles.Order(StringComparer.Ordinal).SelectMany(Keys).Where(key => key.Global)
                     .OrderByDescending(key => key.Level))
            set.TryAdd(key.Key, key.Value);
        foreach (var file in ownFiles)
        {
            var lines = File.ReadAllLines(file);
            foreach (var key in Keys(file))
            {
                if (!set.TryGetValue(key.Key, out var setValue) || Rank(key.Value) is not { } own || Rank(setValue) is not { } shared || own >= shared) continue;
                List<string> comments = [];
                for (var previous = key.Line - 2; previous >= 0; previous--)
                {
                    var text = lines[previous].Trim();
                    if (text.Length == 0 || text[0] is not ('#' or ';')) break;
                    comments.Insert(0, text[1..].Trim());
                }
                yield return new(EditorConfig, SolutionFolder.Shown(file, root), key.Line, key.Id, lines[key.Line - 1].Trim())
                {
                    Annotation = comments.Count == 0 ? null : string.Join('\n', comments), Section = key.Section, Value = key.Value,
                    SetValue = setValue, GlobalConfig = key.Global
                };
            }
        }
    }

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

    // An .editorconfig section as a regular expression: * and ? stay within a folder, ** crosses them, {a,b} is
    // a choice, and a glob without a slash matches a file of that name in any folder.
    public static Regex Glob(string section)
    {
        StringBuilder pattern = new("^");
        var anchored = section.Contains('/', StringComparison.Ordinal);
        if (!anchored) pattern.Append("(?:.*/)?");
        pattern.Append(GlobPattern(section.StartsWith('/') ? section[1..] : section));
        return new(pattern.Append('$').ToString(), RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    }

    private static string GlobPattern(string glob)
    {
        StringBuilder pattern = new();
        for (var index = 0; index < glob.Length; index++)
        {
            var character = glob[index];
            switch (character)
            {
                case '*' when index + 1 < glob.Length && glob[index + 1] == '*':
                    pattern.Append(".*");
                    index++;
                    break;
                case '*':
                    pattern.Append("[^/]*");
                    break;
                case '?':
                    pattern.Append("[^/]");
                    break;
                case '{':
                    var close = glob.IndexOf('}', index);
                    if (close < 0) goto default;
                    pattern.Append("(?:").Append(string.Join('|', glob[(index + 1)..close].Split(',').Select(GlobPattern))).Append(')');
                    index = close;
                    break;
                case '[':
                    var end = glob.IndexOf(']', index);
                    if (end < 0) goto default;
                    var set = glob[(index + 1)..end];
                    pattern.Append('[').Append(set.StartsWith('!') ? "^" + set[1..] : set).Append(']');
                    index = end;
                    break;
                default:
                    pattern.Append(Regex.Escape(character.ToString()));
                    break;
            }
        }
        return pattern.ToString();
    }

    // Rider's key names an inspection in snake case, its report in Pascal case with dots: both reduce to the same
    // letters and digits.
    public static string InspectionKey(string id) => new([.. id.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    // The lines that an accepted-warnings.json accepts: a JSON object whose `accepted` array has objects with a
    // `code`, and optionally the `package` and `version` the line is bound to and a `reason`. nami keeps one in
    // eng/accepted-warnings.json for lines of its gate that no change to its code removes (RefTrace PRD R13).
    public static IEnumerable<Suppression> AcceptedLines(string file, string root)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(file); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { yield break; }
        // A byte-order mark, which the reader below does not skip, counts for no line.
        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) bytes = bytes[3..];
        List<int> lines = [];
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var inAccepted = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1) inAccepted = reader.ValueTextEquals("accepted");
                else if (inAccepted && reader.TokenType == JsonTokenType.StartObject && reader.CurrentDepth == 2)
                    lines.Add(1 + bytes.AsSpan(0, (int)reader.TokenStartIndex).Count((byte)'\n'));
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
}
