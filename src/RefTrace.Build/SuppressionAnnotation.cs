using System.Text.RegularExpressions;
using RefTrace.Core;

namespace RefTrace.Build;

// What a suppression's annotation names as the event after which it can go.
// Kind is version (Name is a package ID, a local tool's package ID or command, or sdk; Operator > or >=),
// framework (no project that compiles the file targets Framework any more), issue (Url is closed), or
// accepted (an accepted-warnings.json entry, bound to Version of Name: it counts again under another one).
public sealed record Trigger(string Kind, string Text)
{
    public string? Name { get; init; }
    public string? Operator { get; init; }
    public string? Version { get; init; }
    public string? Framework { get; init; }
    public string? Url { get; init; }
}

// The annotation a suppression carries: unavoidable with the triggers after which it can go, refactor with the
// issue or pull request that tracks the change that removes it, or fixture, kept for good, and the reason in each
// case. The grammar is the same in every form, one line or the lines of one comment, and needs no `--`, which an XML
// comment cannot hold:
//
//   unavoidable until <trigger> [or <trigger>]...: <reason>
//   refactor until <issue or pull request URL>: <the change that removes it>
//   fixture: <what the tests read in the construct it keeps>
//
//   <trigger>  <package ID, local tool or sdk> > <version>    (also >=)
//              no <target framework>
//              <GitHub issue or pull request URL, or YouTrack issue URL>
//
// A refactor names its tracked item, so that a reason an agent wrote to pass a gate points at work someone can
// see; without one the text is no annotation (owner's review of pull request 31, 2026-12-11). A fixture waits for
// nothing: test input such as a message-less [Obsolete] that the tests read keeps the construct the suppression
// silences, and no event removes it (RefTrace's own Stability.cs, 2026-12-13). It takes no trigger.
//
// Keywords are matched in any case. Text before the keyword on the same line, as `Justification = "..."` has none,
// is not allowed: the annotation starts the comment or the line.
public sealed partial record Annotation(string Kind, IReadOnlyList<Trigger> Triggers, string Reason)
{
    public const string Unavoidable = "unavoidable";
    public const string Refactor = "refactor";
    public const string Fixture = "fixture";

    // The annotation in text, or why text that starts like one is none; null when no line of text starts with a
    // keyword.
    public static (Annotation? Annotation, string? Problem)? Find(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].Trim();
            if (!Keyword().IsMatch(line)) continue;
            // The annotation runs on in the comment's next lines.
            return Parse(string.Join(' ', lines[index..].Select(part => part.Trim()).Where(part => part.Length != 0)));
        }
        return null;
    }

    private static (Annotation?, string?) Parse(string text)
    {
        var match = Grammar().Match(text);
        if (!match.Success)
            return (null, $"\"{Short(text)}\" does not read as `unavoidable until <trigger>: <reason>`, `refactor until <issue or pull request URL>: <change>` or `fixture: <what the tests read>`");
        var kind = match.Groups["kind"].Value.ToLowerInvariant();
        var reason = match.Groups["reason"].Value.Trim();
        if (reason.Length == 0) return (null, $"{kind} needs a reason after the colon");
        if (kind == Fixture)
            return match.Groups["triggers"].Success
                ? (null, "fixture takes no trigger, since it is kept for good: `fixture: <what the tests read>`")
                : (new(kind, [], reason), null);
        if (!match.Groups["triggers"].Success)
            return kind == Unavoidable
                ? (null, "unavoidable needs a trigger that says when it can go: `unavoidable until <package> > <version>: <reason>`, `until no <framework>` or `until <issue URL>`")
                : (null, RefactorNeedsItem);
        List<Trigger> triggers = [];
        foreach (var part in Or().Split(match.Groups["triggers"].Value.Trim()))
        {
            if (Read(part.Trim()) is { } trigger) triggers.Add(trigger);
            else if (kind == Refactor) return (null, RefactorNeedsItem);
            else return (null, $"\"{part.Trim()}\" is no trigger: write `<package, tool or sdk> > <version>`, `no <framework>` or a GitHub or YouTrack issue URL");
        }
        if (kind == Refactor && triggers.Any(trigger => trigger.Kind != "issue")) return (null, RefactorNeedsItem);
        return (new(kind, triggers, reason), null);
    }

    private static Trigger? Read(string text)
    {
        if (VersionTrigger().Match(text) is { Success: true } version && ReleaseCatalog.IsVersion(version.Groups["version"].Value))
            return new("version", text)
            {
                Name = version.Groups["name"].Value, Operator = version.Groups["op"].Value, Version = version.Groups["version"].Value
            };
        if (FrameworkTrigger().Match(text) is { Success: true } framework)
            return new("framework", text) { Framework = framework.Groups["framework"].Value.ToLowerInvariant() };
        if (IssueTrigger().Match(text) is { Success: true } issue)
        {
            var url = "https://" + issue.Groups["url"].Value;
            return IssueTrackers.ApiOf(url) is null ? null : new("issue", text) { Url = url };
        }
        return null;
    }

    private const string RefactorNeedsItem =
        "refactor names the issue or pull request that tracks the change: `refactor until <GitHub or YouTrack URL>: <the change that removes it>`";

    private static string Short(string text) => text.Length <= 80 ? text : text[..77] + "...";

    [GeneratedRegex(@"^(unavoidable|refactor|fixture)(\s|:|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Keyword();

    // `until` and the triggers end at the first colon that is followed by a space or ends the text, so that the
    // colon of `https://` belongs to a trigger.
    [GeneratedRegex(@"^(?<kind>unavoidable|refactor|fixture)\s*(?:\s+until\s+(?<triggers>.+?))?\s*:(?:\s+(?<reason>.*)|(?<reason>)$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Grammar();

    [GeneratedRegex(@"\s+or\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Or();

    [GeneratedRegex(@"^(?<name>[A-Za-z0-9_][A-Za-z0-9_.\-]*)\s*(?<op>>=|>)\s*(?<version>[0-9][0-9A-Za-z.\-+]*)$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionTrigger();

    [GeneratedRegex(@"^no\s+(?<framework>[A-Za-z][A-Za-z0-9.\-]*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FrameworkTrigger();

    [GeneratedRegex(@"^(?:https?://)?(?<url>(?:github\.com/[\w.\-]+/[\w.\-]+/(?:issues|pull)/\d+)|(?:youtrack\.jetbrains\.com/issue/[A-Za-z][A-Za-z0-9_]*-\d+))/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IssueTrigger();
}
