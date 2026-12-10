using System.CommandLine;
using RefTrace.Build;

namespace RefTrace.Cli;

public static partial class CliApplication
{
    private static void AddOutdatedCommand(RootCommand root, Option<bool> json,
        TextWriter output, TextWriter error, MachineHost? host)
    {
        var command = new Command("outdated", "List newer versions of packages, local tools, MSBuild SDKs and the .NET SDK.");
        var solution = new Argument<string>("solution") { Arity = ArgumentArity.ZeroOrOne, DefaultValueFactory = _ => ".", Description = ".slnx, .sln or project file, or a folder with one (default: current directory)." };
        var prerelease = new Option<bool>("--prerelease") { Description = "Compare every version with prereleases too, not only the ones that are prereleases themselves." };
        command.Arguments.Add(solution);
        command.Options.Add(prerelease);
        // The text report is made for agents to read: the terminal view and --plain print the same lines.
        command.SetAction(async (parse, token) =>
        {
            var asJson = parse.GetValue(json);
            try
            {
                var report = await OutdatedInspector.RunAsync(new(parse.GetValue(solution)!, parse.GetValue(prerelease)),
                    host ?? new MachineHost(), token).ConfigureAwait(false);
                if (asJson) WriteJson(output, "outdated", report);
                else await output.WriteAsync((OutdatedText.Render(report) + "\n").AsMemory(), token).ConfigureAwait(false);
                return report.Verdict switch { "pass" => 0, "fail" => 1, _ => 2 };
            }
            catch (OperationCanceledException exception) { return Error(exception, asJson, output, error, plain: true); }
            catch (Exception exception) when (IsInputError(exception)) { return Error(exception, asJson, output, error, plain: true); }
        });
        root.Subcommands.Add(command);
    }
}

internal static class OutdatedText
{
    public static string Render(OutdatedReport report)
    {
        List<string> lines =
        [
            $"ref outdated  {Path.GetRelativePath(Path.GetDirectoryName(report.Root) ?? report.Root, report.Solution).Replace('\\', '/')}",
            "  checked    packages (dotnet list package --outdated); local tools and global.json msbuild-sdks (dotnet package search); "
                + "the global.json SDK (.NET release index)" + (report.Prerelease ? "; prereleases count for every version" : "")
        ];
        var rows = report.Outdated.Select(item => (item.Id, Detail: $"{item.Current} -> {item.Latest} ({item.Step})", Where: Places(item.Places))).ToArray();
        var width = rows.Select(row => row.Id.Length).DefaultIfEmpty().Max();
        var middle = rows.Select(row => row.Detail.Length).DefaultIfEmpty().Max();
        lines.AddRange(rows.Select(row => $"  outdated   {row.Id.PadRight(width)}  {row.Detail.PadRight(middle)}  {row.Where}"));
        lines.AddRange(report.UnreadManifests.Select(manifest =>
            $"  not read   {manifest.Path}: dotnet reads {manifest.ReadInstead} first and stops there (isRoot). Move its tools into that manifest and delete this file."));
        lines.AddRange(Rider(report.Rider));
        lines.AddRange(report.Problems.Select(problem => "  not checked: " + problem));
        lines.AddRange(report.Notes.Select(note => "  " + note));
        lines.Add("");
        var behind = report.Rider.Jb.Count(tool => tool.Update is not null);
        string[] found =
        [
            report.Outdated.Count == 0 ? "" : Plural(report.Outdated.Count, "outdated version"),
            report.UnreadManifests.Count == 0 ? "" : Plural(report.UnreadManifests.Count, "tool manifest") + " that dotnet never reads",
            behind == 0 ? "" : $"{behind} jb older than Rider"
        ];
        var listed = string.Join(", ", found.Where(text => text.Length != 0));
        lines.Add(report.Verdict switch
        {
            "pass" => "PASS  nothing is outdated",
            "fail" => "FAIL  " + listed,
            _ => $"INCOMPLETE  {Plural(report.Problems.Count, "check")} could not run" + (listed.Length == 0 ? "" : "; found so far: " + listed)
        });
        return string.Join('\n', lines);
    }

    private static IEnumerable<string> Rider(RiderComparison rider)
    {
        if (rider.Version is null)
        {
            yield return "  Rider      not found on this machine (looked for Rider.app on macOS), so jb is not compared with it";
            yield break;
        }
        yield return $"  Rider      {rider.Version} ({rider.App})" + (rider.Jb.Count == 0 ? "; no jb is pinned here or installed globally" : "");
        foreach (var tool in rider.Jb)
        {
            var name = tool.Manifest is null ? $"jb {tool.Version}, installed globally," : $"jb {tool.Version}, pinned in {tool.Manifest},";
            yield return tool.Relation switch
            {
                "same" => $"    {name} is Rider's version",
                "newer" => $"    {name} is newer than Rider: update Rider in JetBrains Toolbox",
                _ when tool.Update is null => $"    {name} is older than Rider",
                _ => $"    {name} is older than Rider: {string.Join(' ', tool.Update!)}"
            };
        }
    }

    // Where one outdated version sits: a project path, project names, or the files that pin it.
    private static string Places(IReadOnlyList<string> places)
    {
        if (places.Count == 1) return places[0];
        return places.All(place => place.EndsWith("proj", StringComparison.OrdinalIgnoreCase))
            ? $"{places.Count} projects: {string.Join(", ", places.Select(place => Path.GetFileNameWithoutExtension(place)))}"
            : $"{places.Count} places: {string.Join(", ", places)}";
    }

    private static string Plural(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";
}
