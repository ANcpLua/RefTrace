using System.Text.RegularExpressions;
using RefTrace.Cli;
using RefTrace.Metadata;

namespace RefTrace.Tests;

// The whole text of a report, as it stands on the screen, in a file beside the tests. A change of the output is then a
// change of that file, and whoever reads the pull request sees it. The idea is that of Verify (github.com/VerifyTests).
[TestClass]
public sealed partial class DiffReportTests(TestContext context)
{
    private const string Verified = "DiffReport.verified.txt";

    [TestMethod]
    public async Task Render_IsTheTextBesideTheTests()
    {
        var report = DiffInspector.CompareAssemblies(DiffTruthTableTests.Build("Old"), DiffTruthTableTests.Build("New"));
        var received = Path.Combine(AppContext.BaseDirectory, "DiffReport.received.txt");

        var text = Scrub(DiffText.Render(report).Replace(report.Before.Path, "<old>", StringComparison.Ordinal).Replace(report.After.Path, "<new>", StringComparison.Ordinal));

        await File.WriteAllTextAsync(received, text, context.CancellationToken);
        var verified = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, Verified), context.CancellationToken);
        Assert.AreEqual(Lines(verified), Lines(text), $"If the new text is right, copy {received} to tests/RefTrace.Tests/{Verified}.");
    }

    // What another version, another day or a Debug build writes into the first two lines.
    private static string Scrub(string text)
        => Head().Replace(text, " | v<version> | ${framework} | <build> | <time> | sha256:<hash>");

    private static string Lines(string text) => text.ReplaceLineEndings("\n").TrimEnd();

    [GeneratedRegex(@" \| v[\d.]+ \| (?<framework>[^|]+) \| (Release|Debug) \| [^|]+ \| sha256:[0-9a-f]+", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex Head();
}
