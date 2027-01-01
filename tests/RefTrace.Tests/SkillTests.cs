using System.Text.RegularExpressions;

namespace RefTrace.Tests;

/// <summary>
///     The skill in plugins/debug-trace tells agents which command answers which question. A renamed command or option
///     would send every one of them to an error, so each one it names has to be in the tool's own help.
/// </summary>
[TestClass]
public sealed partial class SkillTests(TestContext context)
{
    private static readonly string s_skill = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Skill", "SKILL.md"));

    [TestMethod]
    public async Task EveryCommandAndOptionTheSkillNames_IsInTheHelp()
    {
        var calls = Calls().Matches(s_skill).Select(static call => call.Groups["call"].Value).Distinct().ToArray();
        Assert.IsGreaterThan(20, calls.Length);
        foreach (var call in calls)
        {
            var words = call.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string[] command = words is ["aot", { } sub, ..] ? ["aot", sub] : [words[0]];
            if (command is ["help" or "version" or "update"]) continue;
            var help = await Fixtures.RunCliAsync(context, ["help", .. command]);
            Assert.AreEqual(0, help.Exit, $"ref {call}: {help.Error}");
            foreach (var option in words.Where(static word => word.StartsWith("--", StringComparison.Ordinal)))
                Assert.Contains($"{option} ", help.Output, $"ref {call}");
        }
    }

    [TestMethod]
    public async Task EveryCommandOfTheTool_IsInTheSkillsTable()
    {
        // Commands a question never starts with: their answer is part of another one's, or they are about the tool.
        string[] elsewhere = ["assets", "versions", "review", "help", "version", "update"];
        var help = await Fixtures.RunCliAsync(context, ["help"]);
        var commands = HelpLine().Matches(help.Output).Select(static line => line.Groups["name"].Value).ToArray();
        Assert.Contains("effects", commands);
        foreach (var command in commands.Except(elsewhere))
            Assert.Contains($"`ref {command}", s_skill, $"ref {command} has no question in SKILL.md");
    }

    [GeneratedRegex(@"`(?:heavy )?ref (?<call>[a-z][^`…]*)`", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex Calls();

    // Blanks and not \s, which runs over the end of a line and saw every second command only.
    [GeneratedRegex(@"^  (?<name>[a-z]+) .* {2,}\S", RegexOptions.ExplicitCapture | RegexOptions.Multiline, 1000)]
    private static partial Regex HelpLine();
}
