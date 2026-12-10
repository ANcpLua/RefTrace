using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace RefTrace.Build;

// An ID that the NoWarn property of some projects keeps out of the build's output and out of Rider's report,
// beyond what the .NET SDK puts there itself. Projects and NamedIn are relative to the solution folder.
// NamedIn lists the MSBuild files of that folder, and the Directory.* files above it, whose NoWarn names
// the ID; it is empty when none does, as when an SDK or a package sets it.
public sealed record NoWarnId(string Id, IReadOnlyList<string> Projects, IReadOnlyList<string> NamedIn);

// A finding whose ID a project names in NoWarn is never raised: the compiler, MSBuild (through
// MSBuildWarningsAsMessages, which the SDK fills from NoWarn) and jb all leave it out, so `ref warnings` cannot
// list it. It says which IDs are hidden that way instead.
public static class NoWarnIds
{
    // What the SDK's own files add, read in SDK 11.0.101 on 2026-12-10: Microsoft.NET.Sdk.CSharp.props and
    // Microsoft.NET.Sdk.VisualBasic.props set these when the project sets none, and Microsoft.NET.ILLink.targets
    // adds IL2121 where trim analysis is on.
    private static readonly HashSet<string> SdkDefaults =
    [
        with(StringComparer.Ordinal), "CS1701", "CS1702", "IL2121", "BC41999", "BC42016", "BC42017", "BC42018", "BC42019",
        "BC42020", "BC42021", "BC42022", "BC42032", "BC42036"
    ];

    private static readonly char[] Separators = [';', ',', ' ', '\t', '\r', '\n'];

    // projects: each project file with the NoWarn values MSBuild evaluated for it, one per target framework.
    // msbuildFiles: the files that can name an ID, of which the ones that are MSBuild XML are read.
    public static IReadOnlyList<NoWarnId> BeyondTheSdk(IEnumerable<(string Project, IReadOnlyList<string> NoWarn)> projects,
        IEnumerable<string> msbuildFiles, string root)
    {
        SortedDictionary<string, SortedSet<string>> hidden = new(StringComparer.Ordinal);
        foreach (var (project, values) in projects)
            foreach (var id in values.SelectMany(value => Ids(value, project)).Where(id => !SdkDefaults.Contains(id)))
            {
                if (!hidden.TryGetValue(id, out var places)) hidden[id] = places = new(StringComparer.Ordinal);
                places.Add(SolutionFolder.Shown(project, root));
            }
        if (hidden.Count == 0) return [];
        var named = msbuildFiles.Where(IsBuildFile).Order(StringComparer.Ordinal)
            .Select(file => (File: SolutionFolder.Shown(file, root), Tokens: Named(file))).Where(file => file.Tokens.Count != 0).ToArray();
        return [.. hidden.Select(id => new NoWarnId(id.Key, [.. id.Value],
            [.. named.Where(file => file.Tokens.Contains(id.Key) || file.Tokens.Contains(Number(id.Key))).Select(file => file.File)]))];
    }

    // The IDs of one NoWarn value as the engines print them. The compilers take a bare number for one of their
    // own warnings: 1591 is CS1591 in a C# project.
    private static IEnumerable<string> Ids(string value, string project)
    {
        var compiler = Path.GetExtension(project).ToLowerInvariant() switch { ".vbproj" => "BC", ".fsproj" => "FS", _ => "CS" };
        return Tokens(value).Select(token => token.StartsWith('#') ? compiler + token[1..] : token);
    }

    // IDs in upper case, a bare number as # with at least four digits, and a compiler's own ID with as many:
    // 618, 0618 and cs618 name the same warning.
    private static IEnumerable<string> Tokens(string value)
        => value.Split(Separators, StringSplitOptions.RemoveEmptyEntries).Where(token => !token.Contains('$') && !token.Contains('@'))
            .Select(token => token.ToUpperInvariant()).Select(token => Digits(token) is { } bare ? "#" + bare
                : token.Length > 2 && IsCompiler(token[..2]) && Digits(token[2..]) is { } own ? token[..2] + own : token);

    private static string? Digits(string text)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number.ToString("D4", CultureInfo.InvariantCulture) : null;

    private static bool IsCompiler(string prefix) => prefix is "CS" or "BC" or "FS";

    // CS1591 as the bare number that a NoWarn can name it by; another ID has none.
    private static string Number(string id) => id.Length > 2 && IsCompiler(id[..2]) && Digits(id[2..]) is { } bare ? "#" + bare : id;

    private static bool IsBuildFile(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".props" or ".targets" or ".csproj" or ".fsproj" or ".vbproj";

    // What the NoWarn elements of one file name; nothing for a file that is missing or no XML.
    private static HashSet<string> Named(string file)
    {
        try
        {
            using var reader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return [with(StringComparer.Ordinal), .. XDocument.Load(reader).Descendants().Where(element => element.Name.LocalName == "NoWarn")
                .SelectMany(element => Tokens(element.Value))];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException) { return []; }
    }
}
