using System.CommandLine;
using RefTrace.Build;

namespace RefTrace.Cli;

public static partial class CliApplication
{
    private static void AddCleanupCommand(RootCommand root, Option<bool> json,
        TextWriter output, TextWriter error, MachineHost? host)
    {
        var command = new Command("cleanup", "Run Rider's cleanup (jb cleanupcode) on the files you name and no others.");
        var files = new Argument<string[]>("file") { Arity = ArgumentArity.OneOrMore, Description = "Files to clean up, for example the ones you changed; relative to the current directory or absolute." };
        var solution = new Option<string>("--solution", "-s") { DefaultValueFactory = _ => ".", Description = "The .slnx or .sln that contains the files, or a folder with one (default: current directory)." };
        var profile = new Option<string>("--profile") { DefaultValueFactory = _ => CleanupInspector.DefaultProfile, Description = "Cleanup profile. The default formats and applies syntax style, and keeps member order and usings; \"Built-in: Full Cleanup\" also removes unused usings, adds readonly and reorders members." };
        var configuration = new Option<string>("--configuration", "-c") { Description = "Configuration jb builds before it cleans up (default: the projects' own, usually Debug)." };
        command.Arguments.Add(files);
        command.Options.Add(solution);
        command.Options.Add(profile);
        command.Options.Add(configuration);
        command.SetAction(async (parse, token) =>
        {
            var asJson = parse.GetValue(json);
            try
            {
                var options = new CleanupOptions(parse.GetValue(files) ?? [], parse.GetValue(solution)!, parse.GetValue(profile), parse.GetValue(configuration));
                var report = await CleanupInspector.RunAsync(options, host ?? new MachineHost(), token).ConfigureAwait(false);
                if (asJson) WriteJson(output, "cleanup", report);
                else await output.WriteAsync((CleanupText.Render(report) + "\n").AsMemory(), token).ConfigureAwait(false);
                return report.Verdict == "pass" ? 0 : 1;
            }
            catch (OperationCanceledException exception) { return Error(exception, asJson, output, error, plain: true); }
            catch (Exception exception) when (IsInputError(exception)) { return Error(exception, asJson, output, error, plain: true); }
        });
        root.Subcommands.Add(command);
    }
}

internal static class CleanupText
{
    public static string Render(CleanupReport report)
    {
        var jb = report.Origin == "tool-manifest" ? $"jb {report.PinnedVersion} pinned in {report.Manifest}" : "global jb";
        List<string> lines =
        [
            $"ref cleanup  {Path.GetRelativePath(Path.GetDirectoryName(report.Root) ?? report.Root, report.Solution).Replace('\\', '/')}",
            $"  jb cleanupcode     {report.Tool}, {jb}  ·  profile {report.Profile}",
            .. report.Files.Select(file => $"  {(file.Changed ? "changed" : "unchanged"),-9}  {file.Path}")
        ];
        var changed = report.Files.Where(file => file.Changed).Select(file => file.Path).ToArray();
        if (changed.Length != 0)
        {
            lines.Add($"  review the edits with: git diff -- {string.Join(' ', changed)}");
            lines.Add("  then build and run the tests: a cleanup changes style, and the build decides whether it still compiles");
        }
        lines.AddRange(report.Notes.Select(note => "  " + note));
        if (report.OtherChanges.Count != 0)
        {
            lines.Add("  these other files changed while jb ran (another agent's edits, or jb went beyond the named files); check them:");
            lines.AddRange(report.OtherChanges.Select(path => "    " + path));
        }
        lines.Add("");
        var counts = $"{Plural(changed.Length, "file")} changed, {report.Files.Count - changed.Length} unchanged";
        lines.Add(report.Verdict == "pass"
            ? $"PASS  {counts}" + (report.WatchedOtherFiles ? "; no other file changed while jb ran" : "")
            : $"FAIL  {Plural(report.OtherChanges.Count, "other file")} changed while jb ran; {counts}");
        return string.Join('\n', lines);
    }

    private static string Plural(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";
}
