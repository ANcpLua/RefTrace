namespace RefTrace.Build;

// The projects that only one engine of `ref warnings`, or neither, judges. jb loads the projects that the
// solution lists, or the one project named; the build compiles what the solution's configuration and the project
// references reach. Paths are full; a listed project keeps the spelling of the solution file, a built one the
// spelling of the disk.
// Skipped: listed, but the solution's build does not start them, because its configuration turns their build off
// (`<Build Project="false" />` in a .slnx). jb leaves out their folders, too, so neither engine judges them.
// Uncompiled: the same, but jb cannot leave out the folder: it holds, or lies in, the folder of a project jb
// inspects, or it is the solution's folder or lies outside it. jb inspects them, so Rider alone judges them.
// Unlisted: built, but not listed, so jb reads them only as the assemblies they compile to and Rider never
// inspects their code; their findings come from the build alone.
public sealed record JudgedProjects(IReadOnlyList<string> Skipped, IReadOnlyList<string> Uncompiled, IReadOnlyList<string> Unlisted)
{
    public static readonly JudgedProjects All = new([], [], []);

    // started: the project files the build in place started; empty when that is not known. Listed projects are
    // compared with it only for a solution whose build in place succeeded: with --files the build compiles the
    // projects of the named files instead, and a build that failed may not have started every project it would.
    public static JudgedProjects Of(string target, string root, bool solutionBuilt, IReadOnlyList<string> started)
    {
        // A project file that no longer exists was a build's temporary one, such as WPF's `*_wpftmp.csproj`.
        var built = started.Where(File.Exists).Select(PathSpelling.RealPath).ToHashSet(SolutionFolder.PathComparer);
        if (built.Count == 0) return All;
        var realRoot = PathSpelling.RealPath(root);
        var listed = ProjectInputs.FindProjects(target).Select(project => (Listed: project, Real: PathSpelling.RealPath(project))).ToArray();
        var known = listed.Select(project => project.Real).ToHashSet(SolutionFolder.PathComparer);
        var unlisted = built.Where(project => !known.Contains(project)).Order(StringComparer.Ordinal).ToArray();
        if (!SolutionFolder.IsSolution(target) || !solutionBuilt) return new([], [], unlisted);
        var notBuilt = listed.Where(project => !built.Contains(project.Real)).ToArray();
        var inspectedListed = listed.Where(project => built.Contains(project.Real)).Select(project => Path.GetDirectoryName(project.Listed)!).ToArray();
        var inspectedReal = listed.Where(project => built.Contains(project.Real)).Select(project => Path.GetDirectoryName(project.Real)!).ToArray();
        // The SDK compiles every file below a project's folder, nested projects' folders included, so neither
        // folder may hold the other. Compare realized paths as well so symlinks and casing differences inside
        // root do not misclassify a skipped project.
        bool Separate((string Listed, string Real) project)
        {
            var realFolder = Path.GetDirectoryName(project.Real)!;
            var listedFolder = Path.GetDirectoryName(project.Listed)!;
            return realFolder.Length > realRoot.Length && SolutionFolder.IsWithin(realFolder, realRoot)
                && !inspectedReal.Any(other => SolutionFolder.IsWithin(other, realFolder) || SolutionFolder.IsWithin(realFolder, other))
                && !inspectedListed.Any(other => SolutionFolder.IsWithin(other, listedFolder) || SolutionFolder.IsWithin(listedFolder, other));
        }
        return new([.. notBuilt.Where(Separate).Select(project => project.Listed).Order(StringComparer.Ordinal)],
            [.. notBuilt.Where(project => !Separate(project)).Select(project => project.Listed).Order(StringComparer.Ordinal)], unlisted);
    }

    // The folders jb leaves out, as its --exclude takes them: relative to the solution's folder.
    public IReadOnlyList<string> Excluded(string root)
    {
        var realRoot = PathSpelling.RealPath(root);
        return [.. Skipped.Select(project =>
        {
            var folder = Path.GetDirectoryName(project)!;
            var shown = SolutionFolder.IsWithin(folder, root)
                ? SolutionFolder.Shown(folder, root)
                : SolutionFolder.Shown(Path.GetDirectoryName(PathSpelling.RealPath(project))!, realRoot);
            return shown + "/**";
        }).Distinct(StringComparer.Ordinal)];
    }

    // What a reader needs to know about them, as notes of the report; none when both engines judged every project.
    public IReadOnlyList<string> Notes(string target, string root)
    {
        List<string> notes = [];
        if (Unlisted.Count != 0)
        {
            var (them, their) = Unlisted.Count == 1 ? ("it", "its") : ("them", "their");
            notes.Add(SolutionFolder.IsSolution(target)
                ? $"Rider never inspects {Names(Unlisted, root)}: the build compiles {them}, but the solution does not list {them}, so jb reads "
                    + $"{them} only as {(Unlisted.Count == 1 ? "an assembly" : "assemblies")} and {their} findings come from the build alone. "
                    + $"List {them} in the solution, or run `ref warnings` on {(Unlisted.Count == 1 ? "it" : "each")}."
                : $"Rider does not inspect {Names(Unlisted, root)}: this run names one project, which jb loads alone, and the build compiles "
                    + $"{them} as {(Unlisted.Count == 1 ? "a reference" : "references")}, so {their} findings come from the build alone. "
                    + $"Run `ref warnings` on the solution for Rider's.");
        }
        if (Skipped.Count != 0)
        {
            var them = Skipped.Count == 1 ? "it" : "them";
            notes.Add($"Neither engine judged {Names(Skipped, root)}: the solution's build skips {them}, because its configuration does not build "
                + $"{them}, so jb skipped {them} as well. Run `ref warnings` on {(Skipped.Count == 1 ? "the project" : "a project")} to judge {them}.");
        }
        if (Uncompiled.Count != 0)
        {
            var (them, their) = Uncompiled.Count == 1 ? ("it", "its") : ("them", "their");
            notes.Add($"Rider alone judged {Names(Uncompiled, root)}: the solution's build skips {them}, and jb could not leave {them} out, because "
                + $"{their} folder holds or lies in the folder of a project it inspects, or is not below the solution's folder. "
                + $"No build compiled {their} code, so a compiler error there is no jb defect.");
        }
        return notes;
    }

    private static string Names(IReadOnlyList<string> projects, string root) => string.Join(", ", projects.Select(project => SolutionFolder.Shown(project, root)));
}
