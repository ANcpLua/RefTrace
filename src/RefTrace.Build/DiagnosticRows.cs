namespace RefTrace.Build;

// One diagnostic at one place, as the build and Rider each saw it.
public sealed record DiagnosticRow(string Level, string Code, string Path, int Line, string Message,
    bool InBuild, bool InRider, string RiderKind, string Help, string Category, int Count = 1)
{
    // The file outside the solution's folder in which MSBuild raised a finding that is listed at its project.
    public string RaisedIn { get; init; } = "";

    public string Where => InBuild && InRider ? "build + Rider" : InBuild ? "build only" : "Rider only";

    // The tool that owns the rule.
    public string Origin => (InBuild, RiderKind) switch
    {
        (false, "inspection") => "ReSharper inspection (Rider's own engine; dotnet build never runs it)",
        // Rider names some compiler warnings together; which one applies, only the compiler says.
        (false, "compiler") when Code.Contains(',') => $"Rider's own copy of the compiler diagnostics {Code.Replace(",", ", ")}",
        (false, "compiler") => $"Rider's own copy of compiler diagnostic {Code}",
        (false, "compiler-error") => "compiler error as Rider parses the code",
        (false, "roslyn") => $"{DiagnosticSources.Of(Code)}, run inside Rider",
        _ => DiagnosticSources.Of(Code)
    };

    // Why only Rider reports a diagnostic that belongs to the build's engine, or where MSBuild raised one that
    // is listed at its project; empty when there is nothing to say.
    public string Note => (InBuild, RiderKind) switch
    {
        (false, "compiler" or "compiler-error") => "the compiler does not report this here: Rider's analysis differs from the compiler's",
        (false, "roslyn") => "the build does not show it: its severity is below warning, or the build does not load it",
        _ when RaisedIn.Length != 0 => $"MSBuild raised it in {RaisedIn}, a file outside the solution's folder such as an SDK's or a package's, for the project it is listed at",
        _ => ""
    };
}

public static class DiagnosticRows
{
    private static int LevelOrder(string level) => level switch { "error" => 0, "warning" => 1, "note" => 2, "none" => 3, _ => 9 };

    // Joins the findings of both engines: the same rule at the same file and line is one row. IDE1006 and
    // Rider's InconsistentNaming at one place are the same finding under two names and share a row. So do a
    // Rider finding whose ID lists several compiler codes and the build's finding of one of them.
    public static IReadOnlyList<DiagnosticRow> Join(IReadOnlyList<EngineFinding> build, IReadOnlyList<EngineFinding> rider)
    {
        Dictionary<(string Code, string Path, int Line), List<EngineFinding>> byPlace = [];
        Dictionary<(string Path, int Line), List<EngineFinding>> errorsByPlace = [];
        foreach (var finding in build)
        {
            var key = (finding.Code, finding.Path, finding.Line);
            if (!byPlace.TryGetValue(key, out var list)) byPlace[key] = list = [];
            list.Add(finding);
            if (finding.Level == "error")
            {
                var place = (finding.Path, finding.Line);
                if (!errorsByPlace.TryGetValue(place, out var errors)) errorsByPlace[place] = errors = [];
                errors.Add(finding);
            }
        }
        Dictionary<(string Path, int Line), EngineFinding> riderNaming = [];
        HashSet<(string Path, int Line)> namingInspections = [];
        foreach (var finding in rider.Where(f => f.Path.Length != 0 && f.Line != 0))
        {
            if (finding.Code == "IDE1006")
            {
                var place = (finding.Path, finding.Line);
                if (!riderNaming.TryGetValue(place, out var existing) || LevelOrder(finding.Level) < LevelOrder(existing.Level))
                    riderNaming[place] = finding;
            }
            else if (finding.Code == "InconsistentNaming") namingInspections.Add((finding.Path, finding.Line));
        }

        HashSet<EngineFinding> matched = new(ReferenceEqualityComparer.Instance);
        Dictionary<(string Code, string Path, int Line, string Message), int> index = [];
        List<DiagnosticRow> rows = [];
        EngineFinding? Pick(IReadOnlyList<EngineFinding>? candidates, string message)
        {
            if (candidates is null || candidates.Count == 0) return null;
            return candidates.FirstOrDefault(candidate => !matched.Contains(candidate) && string.Equals(candidate.Message, message, StringComparison.Ordinal))
                ?? candidates.FirstOrDefault(candidate => !matched.Contains(candidate))
                ?? candidates[^1];
        }
        foreach (var finding in rider)
        {
            var place = (finding.Path, finding.Line);
            // The inspection at this place also gives the rule and the suggested name.
            if (finding.Code == "IDE1006" && namingInspections.Contains(place)) continue;
            EngineFinding? twin = null, alias = null;
            if (finding.Code == "InconsistentNaming" && namingInspections.Contains(place))
            {
                twin = Pick(byPlace.GetValueOrDefault(("IDE1006", finding.Path, finding.Line)), finding.Message);
                alias = riderNaming.GetValueOrDefault(place);
            }
            else if (finding.RiderKind == "compiler-error") twin = Pick(errorsByPlace.GetValueOrDefault(place), finding.Message);
            else if (finding.RiderKind is "compiler" or "roslyn")
                // Of several codes at this place, the one that no Rider finding has taken yet: two broken
                // references on one line can be CS1574 and CS1584.
                twin = Pick(finding.Code.Split(',').SelectMany(code => byPlace.GetValueOrDefault((code, finding.Path, finding.Line)) ?? []).ToArray(), finding.Message);

            var code = (twin ?? alias ?? finding).Code is { Length: not 0 } known ? known : "compiler error";
            var level = new[] { finding, twin, alias }.OfType<EngineFinding>().Select(item => item.Level).MinBy(LevelOrder)!;
            if (twin is not null) matched.Add(twin);
            var help = finding.Help.Length != 0 ? finding.Help : twin?.Help ?? "";
            var raisedIn = twin?.RaisedIn ?? "";
            var key = (code, finding.Path, finding.Line, finding.Message);
            if (index.TryGetValue(key, out var existing))
            {
                var current = rows[existing];
                var mergedLevel = LevelOrder(level) < LevelOrder(current.Level) ? level : current.Level;
                // Rider reports some inspections once per matched element.
                var nextCount = finding.Code != "InconsistentNaming" || code != "IDE1006" ? current.Count + 1 : current.Count;
                rows[existing] = current with
                {
                    Level = mergedLevel,
                    InBuild = current.InBuild || twin is not null,
                    Help = current.Help.Length != 0 ? current.Help : help,
                    RaisedIn = current.RaisedIn.Length != 0 ? current.RaisedIn : raisedIn,
                    Count = nextCount
                };
                continue;
            }
            index[key] = rows.Count;
            rows.Add(new(level, code, finding.Path, finding.Line, finding.Message, twin is not null, true,
                (alias ?? finding).RiderKind, help, finding.Category) { RaisedIn = raisedIn });
        }

        foreach (var finding in build.Where(f => !matched.Contains(f)))
        {
            var key = (finding.Code, finding.Path, finding.Line, finding.Message);
            if (index.TryGetValue(key, out var existing))
            {
                var current = rows[existing];
                rows[existing] = current with
                {
                    Level = LevelOrder(finding.Level) < LevelOrder(current.Level) ? finding.Level : current.Level,
                    InBuild = true,
                    Help = current.Help.Length != 0 ? current.Help : finding.Help,
                    RaisedIn = current.RaisedIn.Length != 0 ? current.RaisedIn : finding.RaisedIn
                };
            }
            else
            {
                index[key] = rows.Count;
                rows.Add(new(finding.Level, finding.Code, finding.Path, finding.Line, finding.Message,
                    true, false, "", finding.Help, "") { RaisedIn = finding.RaisedIn });
            }
        }
        // The message is the last key, so two machines list the same findings in the same order.
        return rows.OrderBy(row => LevelOrder(row.Level)).ThenBy(row => row.Code, StringComparer.Ordinal)
            .ThenBy(row => row.Path, StringComparer.Ordinal).ThenBy(row => row.Line)
            .ThenBy(row => row.Message, StringComparer.Ordinal).ToArray();
    }
}
