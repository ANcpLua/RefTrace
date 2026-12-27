using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace RefTrace.Build;

// What a reader needs to know about the jb version that produced a report.
public static partial class InspectCodeNotes
{
    public const string ToolPackage = "JetBrains.ReSharper.GlobalTools";

    // jb releases that stopped false findings on C# 15 code: the first fixed version and what older ones do.
    // Reproduced with SDK 11.0.101: on 2026-12-09, 2026.3.0.2 reported CS8655 on JetBrains' union repros while
    // 2026.3.1 did not; on 2026-12-18, 2026.3.1 reported .CSharpErrors on `flag ? existing : [with(comparer)]`
    // and `dict ??= [with(comparer)]` while 2026.3.2 reported none.
    private static readonly (int[] FixedIn, string Text)[] Fixes =
    [
        ([2026, 3, 0, 1], "misreads C# 15 `closed` types, causing false Rider-only .CSharpErrors, CS8509 and "
            + "ArrangeTypeModifiers findings (RSRP-505432)"),
        ([2026, 3, 1, 0], "reports a false Rider-only CS8655 on switch expressions over C# 15 unions "
            + "(RSRP-505479, RSRP-505485)"),
        ([2026, 3, 2, 0], "misreads C# 15 collection expressions with `with(...)` in `??=` and `?:` expressions, "
            + "causing false Rider-only .CSharpErrors (RSRP-505490)")
    ];

    // The version in InspectCode's SARIF name, such as "JetBrains Inspect Code 2026.3.0.2"; empty when it has none.
    public static string ToolVersion(string toolName)
        => ToolNameVersion().Match(toolName) is { Success: true } match ? match.Groups[1].Value : "";

    // pinned says where the update goes: into the repository's tool manifest, or into the global tools.
    public static string KnownFalseFindings(string toolName, bool pinned, bool updateHint = true)
    {
        var version = ToolVersion(toolName);
        if (version.Length == 0) return "";
        var key = VersionKey(version);
        var missing = Fixes.Where(fix => Compare(key, fix.FixedIn) < 0).Select(fix => fix.Text).ToArray();
        if (missing.Length == 0) return "";
        var note = $"This InspectCode version {string.Join(" and ", missing)}.";
        // The version line, when Rider is installed, gives the one command that matches Rider.
        return updateHint ? $"{note} Update with `{UpdateCommand(pinned)}`." : note;
    }

    // Says when jb and Rider differ, since each version can report other findings.
    public static string VersionGap(string toolName, string riderVersion, bool pinned)
    {
        var jb = ToolVersion(toolName);
        if (jb.Length == 0 || !RiderVersionText().IsMatch(riderVersion)) return "";
        var order = Compare(VersionKey(jb), VersionKey(riderVersion));
        if (order < 0)
            return $"jb {jb} is older than Rider {riderVersion}, so Rider can show findings that this report doesn't: "
                + $"{UpdateCommand(pinned)} --version {riderVersion}";
        return order > 0
            ? $"jb {jb} is newer than Rider {riderVersion}, so this report can show findings that Rider doesn't: update Rider in JetBrains Toolbox"
            : "";
    }

    // Compiler errors that Rider reports where the build reports none.
    public static int RiderOnlyErrorCount(IReadOnlyList<DiagnosticRow> rows) => rows.Count(IsRiderOnlyError);

    // What a compiler error that only Rider reports most likely is. jb --no-build reads packages, source generators
    // and generated code from the solution's own bin and obj, which `ref warnings` builds in place before it
    // inspects, and jb leaves out the projects that the build skips. So after a build without an error such a
    // finding is jb's reading of code the compiler accepts: jb 2026.3.1 read `condition ? dictionary :
    // [with(comparer)]`, valid C# 15, as 9 compiler errors (2026-12-10; fixed in 2026.3.2, checked 2026-12-18). It still counts: Rider shows it as an
    // error, and the same kind of finding, 7 names jb could not resolve, was how a run that read the wrong outputs
    // showed (2026-12-10, fixed in 0.19.0). compiled is false when jb inspected code that no build compiled, or
    // lacks outputs it reads; a note says which. After a failed build the outputs Rider reads can be missing.
    public static string RiderOnlyErrors(IReadOnlyList<DiagnosticRow> rows, bool buildSucceeded, bool compiled = true)
    {
        if (buildSucceeded)
        {
            var count = RiderOnlyErrorCount(rows);
            if (count == 0) return "";
            var (errors, places) = count == 1 ? ("1 compiler error", "this place") : ($"{count} compiler errors", "these places");
            var counts = $"{(count == 1 ? "It counts as an error" : "They count as errors")}, as Rider shows {(count == 1 ? "it" : "them")}";
            return compiled
                ? $"Rider reports {errors} where the build, which succeeded, reports none: jb most likely misreads code the compiler "
                    + $"accepts at {places} (a jb defect). {counts}: write that code in a form both engines accept, or raise jb once a release reads it."
                : $"Rider reports {errors} where the build, which succeeded, reports none. What a note here names can explain "
                    + $"{(count == 1 ? "it" : "them")}: code that no build compiled, or outputs jb could not read; otherwise jb most likely misreads "
                    + $"code the compiler accepts (a jb defect). {counts}.";
        }
        var names = rows.Count(row => IsRiderOnlyError(row) && row.Message.StartsWith("Cannot resolve symbol", StringComparison.Ordinal));
        return names == 0 ? ""
            : $"Rider can't resolve {names} name{(names == 1 ? "" : "s")} where the build reports no error. The build failed, so the "
                + "generated code and source generators that Rider reads from the solution's own bin and obj can be missing: "
                + "fix the build's errors first.";
    }

    private static bool IsRiderOnlyError(DiagnosticRow row) => row is { RiderKind: "compiler-error", InBuild: false };

    public static string NamingDefaults(IReadOnlyList<EngineFinding> rider)
    {
        var rules = rider.Where(finding => finding.Code == "InconsistentNaming")
            .Select(finding => BuiltInNamingRule().Match(finding.Message)).Where(match => match.Success)
            .Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (rules.Length == 0) return "";
        return $"Rider uses its naming defaults for symbols without a matching .editorconfig rule ({string.Join(", ", rules)}). "
            + "Give both engines the same rules with dotnet_naming entries in .editorconfig; ANcpLua.NET.Sdk ships such a "
            + "block as NamingConvention.editorconfig.";
    }

    // Rider's version from the first installed app bundle; empty when none is found. JetBrains Toolbox
    // installs Rider there and does not update jb, which is a separate .NET tool.
    public static string RiderVersion(IEnumerable<string> apps)
    {
        foreach (var app in apps)
        {
            try
            {
                // From a stream: XmlReader reads a path as a URI, in which # and % have a meaning of their own.
                using var stream = File.OpenRead(Path.Combine(app, "Contents", "Info.plist"));
                using var reader = XmlReader.Create(stream,
                    new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
                var entries = XDocument.Load(reader).Root?.Element("dict")?.Elements().ToArray() ?? [];
                var key = Array.FindIndex(entries, entry => entry.Name == "key" && entry.Value == "CFBundleShortVersionString");
                if (key >= 0 && key + 1 < entries.Length) return entries[key + 1].Value.Trim();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException) { }
        }
        return "";
    }

    public static IReadOnlyList<string> DefaultRiderApps() => OperatingSystem.IsMacOS()
        ? ["/Applications/Rider.app", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications", "Rider.app")]
        : [];

    private static string UpdateCommand(bool pinned) => pinned
        ? $"dotnet tool update {ToolPackage}"
        : $"dotnet tool update -g {ToolPackage}";

    // jb 2026.3.0 calls itself 2026.3.
    private static int[] VersionKey(string version)
    {
        var numbers = version.Split('.')
            .Select(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : int.MaxValue).ToList();
        while (numbers.Count < 4) numbers.Add(0);
        return [.. numbers];
    }

    private static int Compare(int[] first, int[] second)
    {
        for (var index = 0; index < Math.Min(first.Length, second.Length); index++)
            if (first[index] != second[index]) return first[index].CompareTo(second[index]);
        return first.Length.CompareTo(second.Length);
    }

    [GeneratedRegex(@"\bInspect ?Code\s+(\d+(?:\.\d+)*)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ToolNameVersion();

    [GeneratedRegex(@"^\d+(?:\.\d+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex RiderVersionText();

    [GeneratedRegex(@"\brule '(Local constants|[A-Z][^'()\n]* \([^'()\n]+\))'", RegexOptions.CultureInvariant)]
    private static partial Regex BuiltInNamingRule();
}
