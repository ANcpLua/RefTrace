namespace RefTrace.Build;

// One diagnostic at one place, as the build and Rider each saw it.
public sealed record DiagnosticRow(string Level, string Code, string Path, int Line, string Message,
    bool InBuild, bool InRider, string RiderKind, string Help, string Category, int Count = 1)
{
    public string Where => InBuild && InRider ? "build + Rider" : InBuild ? "build only" : "Rider only";

    // The tool that owns the rule.
    public string Origin => (InBuild, RiderKind) switch
    {
        (false, "inspection") => "ReSharper inspection (Rider's own engine; dotnet build never runs it)",
        (false, "compiler") => $"Rider's own copy of compiler diagnostic {Code}",
        (false, "compiler-error") => "compiler error as Rider parses the code",
        (false, "roslyn") => $"{DiagnosticSources.Of(Code)}, run inside Rider",
        _ => DiagnosticSources.Of(Code)
    };

    // Why only Rider reports a diagnostic that belongs to the build's engine; empty when there is nothing to say.
    public string Note => (InBuild, RiderKind) switch
    {
        (false, "compiler" or "compiler-error") => "the compiler does not report this here: Rider's analysis differs from the compiler's",
        (false, "roslyn") => "the build does not show it: its severity is below warning, or the build does not load it",
        _ => ""
    };
}

public static class DiagnosticRows
{
    private static int LevelOrder(string level) => level switch { "error" => 0, "warning" => 1, "note" => 2, "none" => 3, _ => 9 };

    // Joins the findings of both engines: the same rule at the same file and line is one row. IDE1006 and
    // Rider's InconsistentNaming at one place are the same finding under two names and share a row.
    public static IReadOnlyList<DiagnosticRow> Join(IReadOnlyList<EngineFinding> build, IReadOnlyList<EngineFinding> rider)
    {
        Dictionary<(string Code, string Path, int Line), EngineFinding> byPlace = [];
        Dictionary<(string Path, int Line), EngineFinding> firstError = [];
        foreach (var finding in build)
        {
            byPlace[(finding.Code, finding.Path, finding.Line)] = finding;
            if (finding.Level == "error") firstError.TryAdd((finding.Path, finding.Line), finding);
        }
        Dictionary<(string Path, int Line), EngineFinding> riderNaming = [];
        HashSet<(string Path, int Line)> namingInspections = [];
        foreach (var finding in rider.Where(f => f.Path.Length != 0 && f.Line != 0))
        {
            if (finding.Code == "IDE1006") riderNaming[(finding.Path, finding.Line)] = finding;
            else if (finding.Code == "InconsistentNaming") namingInspections.Add((finding.Path, finding.Line));
        }

        HashSet<(string Code, string Path, int Line)> matched = [];
        Dictionary<(string Code, string Path, int Line, string Message), int> index = [];
        List<DiagnosticRow> rows = [];
        foreach (var finding in rider)
        {
            var place = (finding.Path, finding.Line);
            // The inspection at this place also gives the rule and the suggested name.
            if (finding.Code == "IDE1006" && namingInspections.Contains(place)) continue;
            EngineFinding? twin = null, alias = null;
            if (finding.Code == "InconsistentNaming" && namingInspections.Contains(place))
            {
                twin = byPlace.GetValueOrDefault(("IDE1006", finding.Path, finding.Line));
                alias = riderNaming.GetValueOrDefault(place);
            }
            else if (finding.RiderKind == "compiler-error") twin = firstError.GetValueOrDefault(place);
            else if (finding.RiderKind is "compiler" or "roslyn") twin = byPlace.GetValueOrDefault((finding.Code, finding.Path, finding.Line));

            var code = (twin ?? alias ?? finding).Code is { Length: not 0 } known ? known : "compiler error";
            var level = finding.Level;
            if (code == "IDE1006")
                level = new[] { finding, twin, alias }.OfType<EngineFinding>().Select(item => item.Level).MinBy(LevelOrder)!;
            if (twin is not null) matched.Add((twin.Code, twin.Path, twin.Line));
            var key = (code, finding.Path, finding.Line, finding.Message);
            if (index.TryGetValue(key, out var existing))
            {
                // Rider reports some inspections once per matched element.
                if (finding.Code != "InconsistentNaming" || code != "IDE1006")
                    rows[existing] = rows[existing] with { Count = rows[existing].Count + 1 };
                continue;
            }
            index[key] = rows.Count;
            rows.Add(new(level, code, finding.Path, finding.Line, finding.Message, twin is not null, true,
                (alias ?? finding).RiderKind, finding.Help.Length != 0 ? finding.Help : twin?.Help ?? "", finding.Category));
        }

        foreach (var finding in build.Where(f => !matched.Contains((f.Code, f.Path, f.Line))))
        {
            var row = new DiagnosticRow(finding.Level, finding.Code, finding.Path, finding.Line, finding.Message,
                true, false, "", finding.Help, "");
            var key = (finding.Code, finding.Path, finding.Line, finding.Message);
            if (index.TryGetValue(key, out var existing)) rows[existing] = row;
            else
            {
                index[key] = rows.Count;
                rows.Add(row);
            }
        }
        // The message is the last key, so two machines list the same findings in the same order.
        return rows.OrderBy(row => LevelOrder(row.Level)).ThenBy(row => row.Code, StringComparer.Ordinal)
            .ThenBy(row => row.Path, StringComparer.Ordinal).ThenBy(row => row.Line)
            .ThenBy(row => row.Message, StringComparer.Ordinal).ToArray();
    }
}
