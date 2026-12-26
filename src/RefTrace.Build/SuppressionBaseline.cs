using System.Text.RegularExpressions;
using RefTrace.Core;

namespace RefTrace.Build;

// The branch the suppressions are compared with: its name as Git shows it, and the merge base with HEAD.
public sealed record SuppressionsBase(string Ref, string Commit);

// What a branch adds: each suppression written since the merge base of HEAD and the default branch, and each one
// whose annotation is new or changed there, so that a reviewer reads them first (owner's review of pull request 31,
// 2026-12-11: under a green gate an agent can write the reason that lets its own suppression pass). The working
// tree counts, committed or not. The default branch is the one origin/HEAD names, else the first of origin/main,
// origin/master, main and master that exists.
public static partial class SuppressionBaseline
{
    public const string Added = "added";
    public const string Reason = "reason";

    private static readonly string[] Candidates =
        ["refs/remotes/origin/HEAD", "refs/remotes/origin/main", "refs/remotes/origin/master", "refs/heads/main", "refs/heads/master"];

    public sealed record Comparison(SuppressionsBase? Base, string? Problem, IReadOnlyDictionary<Suppression, string> New);

    // Git that cannot run, or does not answer in time, leaves the report as it is, without the comparison.
    public static async Task<Comparison> CompareAsync(string root, IReadOnlyList<Suppression> current,
        Func<string, IReadOnlyList<string>, string, TimeSpan, Task<ProcessResult>> start)
    {
        try { return await CompareCoreAsync(root, current, start).ConfigureAwait(false); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InspectionException or IOException)
        {
            return new(null, "git could not run: " + error.Message, new Dictionary<Suppression, string>());
        }
    }

    private static async Task<Comparison> CompareCoreAsync(string root, IReadOnlyList<Suppression> current,
        Func<string, IReadOnlyList<string>, string, TimeSpan, Task<ProcessResult>> start)
    {
        Dictionary<Suppression, string> found = [];
        // The settings that would change the paths and headers below are set to Git's defaults.
        Task<ProcessResult> Git(params IReadOnlyList<string> arguments) => start("git",
            ["-c", "core.quotePath=false", "-c", "diff.relative=false", "-c", "diff.noprefix=false", "-c", "diff.mnemonicPrefix=false", .. arguments],
            root, TimeSpan.FromMinutes(2));

        var where = await Git("rev-parse", "--show-prefix").ConfigureAwait(false);
        if (where.ExitCode != 0) return new(null, "the solution's folder is in no Git repository", found);
        var prefix = where.Output.Trim();
        var refs = await Git(["for-each-ref", "--format=%(refname)%09%(symref)", .. Candidates]).ConfigureAwait(false);
        Dictionary<string, string> existing = new(StringComparer.Ordinal);
        foreach (var line in refs.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            existing[line.Split('\t')[0]] = line.Contains('\t', StringComparison.Ordinal) ? line.Split('\t')[1] : "";
        var chosen = existing.TryGetValue(Candidates[0], out var head) && head.Length != 0 ? head
            : Candidates.Skip(1).FirstOrDefault(existing.ContainsKey);
        if (chosen is null) return new(null, "no default branch: neither origin/HEAD nor origin/main, origin/master, main or master exists here", found);
        var name = chosen.StartsWith("refs/remotes/", StringComparison.Ordinal) ? chosen["refs/remotes/".Length..] : chosen.Replace("refs/heads/", "", StringComparison.Ordinal);
        var mergeBase = await Git("merge-base", "HEAD", chosen).ConfigureAwait(false);
        if (mergeBase.ExitCode != 0 || mergeBase.Output.Trim().Length == 0)
            return new(null, $"HEAD and {name} have no merge base here: a shallow clone, or a branch without a commit", found);
        var commit = mergeBase.Output.Trim();
        SuppressionsBase compared = new(name, commit);

        // The files that differ from the merge base, with the path a renamed file had there, and the files Git does
        // not track yet, in the whole repository (:/), by their path from its folder; each is shown from the
        // solution's folder, as the suppressions are. A copied or added file had nothing there.
        var changed = await Git("diff", "--name-status", "-z", "-M", "--no-ext-diff", commit).ConfigureAwait(false);
        if (changed.ExitCode != 0) return new(null, $"git diff against {name} failed: {SolutionFolder.FirstLines(changed)}", found);
        var untracked = await Git("ls-files", "--others", "--exclude-standard", "-z", "--full-name", "--", ":/").ConfigureAwait(false);
        string Shown(string fromTop) => Path.GetRelativePath(prefix.Length == 0 ? "." : prefix, fromTop).Replace('\\', '/');
        // Shown path: the path from the repository's folder now, and the one at the merge base (null: none there).
        Dictionary<string, (string Now, string? Then)> files = new(StringComparer.Ordinal);
        List<string> deleted = [];
        var fields = changed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < fields.Length;)
        {
            var status = fields[index];
            if (status.Length != 0 && status[0] is 'R' or 'C' && index + 2 < fields.Length)
            {
                files[Shown(fields[index + 2])] = (fields[index + 2], status[0] == 'R' ? fields[index + 1] : null);
                index += 3;
                continue;
            }
            if (index + 1 < fields.Length)
            {
                if (status == "D") deleted.Add(fields[index + 1]);
                else files[Shown(fields[index + 1])] = (fields[index + 1], status == "A" ? null : fields[index + 1]);
            }
            index += 2;
        }
        HashSet<string> untrackedShown = new(StringComparer.Ordinal);
        if (untracked.ExitCode == 0)
            foreach (var fromTop in untracked.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var shownPath = Shown(fromTop);
                files[shownPath] = (fromTop, null);
                untrackedShown.Add(shownPath);
            }
        // A file moved without `git mv` is a deletion and an untracked file: an untracked file whose name exactly one
        // deleted file had was moved from there (explicitly added or copied files had nothing at the merge base).
        foreach (var shown in untrackedShown)
            if (files.TryGetValue(shown, out var file) && file.Then is null
                && deleted.Where(gone => Path.GetFileName(gone) == Path.GetFileName(file.Now)).ToArray() is [var from])
                files[shown] = (file.Now, from);
        var touched = current.Where(suppression => files.ContainsKey(suppression.Path)).GroupBy(suppression => suppression.Path, StringComparer.Ordinal).ToArray();
        if (touched.Length == 0) return new(compared, null, found);

        // The lines each file added, from one diff without context: of the touched files when they are few, else of
        // all, so that the command line stays short (Windows takes 32,767 characters).
        var tracked = touched.Select(group => files[group.Key]).Where(file => file.Then is not null).ToArray();
        Dictionary<string, HashSet<int>> addedLines = new(StringComparer.Ordinal);
        if (tracked.Length != 0)
        {
            IEnumerable<string> paths = tracked.Length > 50 ? [] : ["--", .. tracked.SelectMany(file => (string[])[file.Now, file.Then!]).Distinct(StringComparer.Ordinal).Select(path => ":(top,literal)" + path)];
            var diff = await Git(["diff", "-U0", "--no-color", "--no-ext-diff", "-M", "--src-prefix=a/", "--dst-prefix=b/", commit, .. paths]).ConfigureAwait(false);
            HashSet<int>? lines = null;
            var inHeader = false;
            foreach (var line in diff.Output.Split('\n'))
            {
                if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                {
                    inHeader = true;
                    lines = null;
                }
                else if (inHeader && line.StartsWith("+++ ", StringComparison.Ordinal))
                {
                    // Git ends the header of a path with a space with a tab.
                    var target = line[4..].TrimEnd('\r', '\t');
                    lines = null;
                    if (!target.StartsWith("b/", StringComparison.Ordinal)) continue;
                    var shown = Shown(target[2..]);
                    if (!addedLines.TryGetValue(shown, out lines)) addedLines[shown] = lines = [];
                }
                else if (lines is not null && Hunk().Match(line) is { Success: true } hunk)
                {
                    inHeader = false;
                    var from = int.Parse(hunk.Groups["start"].Value, System.Globalization.CultureInfo.InvariantCulture);
                    var count = hunk.Groups["count"].Success ? int.Parse(hunk.Groups["count"].Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
                    for (var number = from; number < from + count; number++) lines.Add(number);
                }
            }
        }

        foreach (var file in touched)
        {
            var then = files[file.Key].Then;
            // cat-file reads the blob by its name alone. `git show <commit>:<path>` also checks that no file of that name
            // is in the working tree, and dies where that name is too long to stat: past Windows' 260 characters on
            // GitHub's runner (2026-12-11), past 255 bytes in one part on Linux and macOS, and each suppression of the
            // file counted as new.
            var before = then is null ? null : await Git("cat-file", "blob", $"{commit}:{then}").ConfigureAwait(false) is { ExitCode: 0 } shown ? shown.Output : null;
            var earlier = before is null ? [] : Read(file.Key, before, root).ToArray();
            var fresh = addedLines.GetValueOrDefault(file.Key);
            foreach (var same in file.GroupBy(Identity))
            {
                var thenSame = earlier.Where(suppression => Identity(suppression) == same.Key).ToArray();
                // More of one suppression than at the merge base: the ones on added lines are the new ones.
                var surplus = same.Count() - thenSame.Length;
                var ordered = same.OrderBy(suppression => fresh is null || before is null || fresh.Contains(suppression.Line) ? 0 : 1).ThenByDescending(suppression => suppression.Line).ToArray();
                foreach (var suppression in ordered.Take(Math.Max(0, surplus))) found[suppression] = Added;
                HashSet<string> reasons = [.. thenSame.Select(suppression => Normalized(suppression.Annotation))];
                foreach (var suppression in ordered.Skip(Math.Max(0, surplus)))
                    if (Normalized(suppression.Annotation) is { Length: not 0 } reason && !reasons.Contains(reason)) found[suppression] = Reason;
            }
        }
        return new(compared, null, found);
    }

    // A suppression is the same one when its form, file and ID are, and for a rule key its section, for an accepted
    // line its package and version; its line, the other IDs written with it and its annotation can change.
    private static (string, string, string, string) Identity(Suppression suppression)
        => (suppression.Form, suppression.Path, suppression.Id,
            suppression.Section ?? (suppression.Package is null ? suppression.Version ?? "" : $"{suppression.Package}|{suppression.Version ?? ""}"));

    private static string Normalized(string? annotation) => annotation is null ? "" : string.Join(' ', annotation.Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    // The suppressions a file wrote at the merge base, read as the inventory reads them today. A rule key counts
    // whatever its severity, so that a key that only now sets a rule lower than the shared rule set counts as new.
    private static IEnumerable<Suppression> Read(string shown, string text, string root)
    {
        var name = Path.GetFileName(shown);
        var file = Path.GetFullPath(Path.Combine(root, shown));
        var extension = Path.GetExtension(shown).ToLowerInvariant();
        switch (extension)
        {
            case ".cs":
                return SourceSuppressions.Read(shown, text).Suppressions;
            case ".props" or ".targets" or ".csproj":
                return ProjectSuppressions.NoWarnEntries(file, root, text);
        }
        if (name.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase)
            || extension is ".globalconfig" or ".editorconfig")
        {
            var lines = text.ReplaceLineEndings("\n").Split('\n');
            return ProjectSuppressions.Keys(file, text).Select(key => new Suppression(ProjectSuppressions.EditorConfig, shown, key.Line, key.Id, lines[key.Line - 1].Trim())
            {
                Annotation = Above(lines, key.Line), Section = key.Section
            });
        }
        return name.Equals(ProjectSuppressions.AcceptedFile, StringComparison.OrdinalIgnoreCase) ? ProjectSuppressions.AcceptedLines(file, root, text) : [];
    }

    // The comment lines directly above a rule key, as ProjectSuppressions.Lowered reads them.
    private static string? Above(string[] lines, int line)
    {
        List<string> comments = [];
        for (var previous = line - 2; previous >= 0; previous--)
        {
            var text = lines[previous].Trim();
            if (text.Length == 0 || text[0] is not ('#' or ';')) break;
            comments.Insert(0, text[1..].Trim());
        }
        return comments.Count == 0 ? null : string.Join('\n', comments);
    }

    [GeneratedRegex(@"^@@ -\d+(?:,\d+)? \+(?<start>\d+)(?:,(?<count>\d+))? @@", RegexOptions.CultureInvariant)]
    private static partial Regex Hunk();
}
