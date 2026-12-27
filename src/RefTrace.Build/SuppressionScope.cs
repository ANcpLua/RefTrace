using System.Text;

namespace RefTrace.Build;

// Where a suppression belongs, read from what it silences, so that nobody has to remember the rule: the narrowest
// honest scope (owner's review of pull request 31, 2026-12-11). One place takes a #pragma or an attribute with its
// reason, one file a section of the .editorconfig, a whole project NoWarn, which only an ID that no line of code
// carries needs (a package's, NuGet's, MSBuild's or the SDK's), and every repository the shared rule set.
// Findings in several files leave the choice between a section per file and the shared rule set, which only the
// owner of the rule set can make.
public static class SuppressionScope
{
    public const string Place = "place";
    public const string File = "file";
    public const string Files = "files";
    public const string Project = "project";
    private static readonly string[] Order = [Place, File, Files, Project];

    // The scope that what it silences needs, and the narrower form to write when the suppression reaches further.
    public static (string Scope, string? Narrower) Of(Suppression suppression, IReadOnlyList<SilencedFinding> silenced)
    {
        if (silenced.Count == 0) return (Place, null);
        var needed = Needed(silenced);
        return Array.IndexOf(Order, needed) >= Array.IndexOf(Order, Reach(suppression)) ? (needed, null) : (needed, Narrower(needed, suppression, silenced));
    }

    // A finding outside the C# files (a project file, a package's assembly, NuGet) has no line of code to hold a
    // suppression; one line is one place, one file one file.
    private static string Needed(IReadOnlyList<SilencedFinding> silenced)
    {
        if (silenced.Any(finding => !finding.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))) return Project;
        if (silenced.Select(finding => finding.Path).Distinct(StringComparer.Ordinal).Skip(1).Any()) return Files;
        return silenced.Select(finding => finding.Line).Distinct().Skip(1).Any() ? File : Place;
    }

    // How far a suppression reaches as written: a #pragma or a ReSharper region that nothing ends runs to the end
    // of its file, an assembly attribute without a Target covers the assembly. A rule key in a section that names
    // one path (with a slash, without a wildcard) reaches that file, one that names a file without a slash every
    // file of that name, in any folder; NoWarn, a global rule file and a section with a wildcard reach more.
    public static string Reach(Suppression suppression) => suppression.Form switch
    {
        SourceSuppressions.Pragma or SourceSuppressions.ReSharper => !suppression.Once && suppression.EndLine == int.MaxValue ? File : Place,
        SourceSuppressions.Attribute => suppression.AssemblyLevel && suppression.Target is null ? Project : Place,
        ProjectSuppressions.EditorConfig when !suppression.GlobalConfig && suppression.Section is { Length: not 0 } section
            && section.IndexOfAny(['*', '?', '[', '{', ',']) < 0 => section.Contains('/', StringComparison.Ordinal) ? File : Files,
        _ => Project
    };

    private static string Narrower(string needed, Suppression suppression, IReadOnlyList<SilencedFinding> silenced)
    {
        var rider = silenced.All(finding => finding.Engine == "rider");
        var codes = silenced.Select(finding => finding.Code).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var first = silenced[0];
        var listed = string.Join(", ", codes);
        switch (needed)
        {
            case Place when rider:
                return $"`// ReSharper disable once {listed}` above {first.Path}:{first.Line} (one place)";
            case Place when suppression.Form == SourceSuppressions.Pragma && suppression.Path == first.Path:
                return $"`#pragma warning restore {listed}` after {first.Path}:{first.Line} (one place)";
            case Place:
                return $"`#pragma warning disable {listed}` above {first.Path}:{first.Line} and `#pragma warning restore {listed}` after it (one place)";
            case File:
                return $"`[{first.Path}]` with {string.Join(" and ", codes.Select(code => $"`{Key(code, rider)} = none`"))} in the .editorconfig of the solution's folder (one file)";
            default:
                var files = silenced.Select(finding => finding.Path).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                return $"an .editorconfig section for each file ({string.Join(", ", files.Take(3))}{(files.Length > 3 ? $" and {files.Length - 3} more" : "")}), "
                    + $"or the shared rule set if every repository should have {listed} lower";
        }
    }

    // The rule file's key for a diagnostic ID or for Rider's inspection: UnusedMethodReturnValue.Local is
    // resharper_unused_method_return_value_local_highlighting.
    public static string Key(string code, bool rider)
    {
        if (!rider) return $"dotnet_diagnostic.{code}.severity";
        StringBuilder snake = new("resharper_");
        for (var index = 0; index < code.Length; index++)
        {
            var character = code[index];
            if (!char.IsLetterOrDigit(character))
            {
                if (snake[^1] != '_') snake.Append('_');
                continue;
            }
            if (char.IsUpper(character) && index > 0 && char.IsLetterOrDigit(code[index - 1]) && (!char.IsUpper(code[index - 1])
                    || (index + 1 < code.Length && char.IsLower(code[index + 1]))))
                snake.Append('_');
            snake.Append(char.ToLowerInvariant(character));
        }
        if (snake[^1] != '_') snake.Append('_');
        return snake.Append("highlighting").ToString();
    }
}
