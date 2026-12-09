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
    // Both reproduced with SDK 11.0.101 on 2026-12-09: 2026.3.0.2 reports CS8655 on JetBrains' repros, 2026.3.1 does not.
    private static readonly (int[] FixedIn, string Text)[] Fixes =
    [
        ([2026, 3, 0, 1], "misreads C# 15 `closed` types, causing false Rider-only .CSharpErrors, CS8509 and "
            + "ArrangeTypeModifiers findings (RSRP-505432)"),
        ([2026, 3, 1, 0], "reports a false Rider-only CS8655 on switch expressions over C# 15 unions "
            + "(RSRP-505479, RSRP-505485)")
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

    // jb --no-build reads source generators and references from the solution's own bin and obj. Rider's own
    // C# errors, from a language feature it doesn't know yet, also show as Rider only, but a rebuild doesn't
    // change those. A stale output shows as names Rider can't resolve.
    public static string StaleOutputs(IReadOnlyList<DiagnosticRow> rows, bool buildSucceeded)
    {
        var count = rows.Count(row => row is { RiderKind: "compiler-error", InBuild: false }
            && row.Message.StartsWith("Cannot resolve symbol", StringComparison.Ordinal));
        if (!buildSucceeded || count == 0) return "";
        return $"Rider can't resolve {count} name{(count == 1 ? "" : "s")} the build compiles. jb reads source generators "
            + "and references from the solution's own bin and obj, which this command's build leaves alone: if those are "
            + "missing or stale, run `dotnet build` on the solution, then `ref warnings` again.";
    }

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
                using var reader = XmlReader.Create(Path.Combine(app, "Contents", "Info.plist"),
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
