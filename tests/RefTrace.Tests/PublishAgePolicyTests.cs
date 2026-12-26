using System.Text.Json;
using NuGet.Configuration;
using RefTrace.Cli;
using RefTrace.Core;

namespace RefTrace.Tests;

[TestClass]
public sealed class PublishAgePolicyTests(TestContext context)
{
    private static readonly DateTimeOffset CollectedAt = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    private string DirectoryWith(string configuration)
    {
        var directory = Path.Combine(context.TestTempDirectory!, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "nuget.config"), configuration);
        return directory;
    }

    private PublishAgePolicy Load(string configuration) =>
        PublishAgePolicy.Load(Settings.LoadSpecificSettings(DirectoryWith(configuration), "nuget.config"));

    private const string Configured = """
        <configuration>
          <packageSources>
            <clear />
            <add key="nuget.org" value="https://api.nuget.org/v3/index.json" minPublishAgeHours="72" />
            <add key="Contoso" value="https://contoso.test/nuget/v3/index.json" />
          </packageSources>
          <minPublishAgeExceptions>
            <package pattern="Contoso.*" />
          </minPublishAgeExceptions>
        </configuration>
        """;

    [TestMethod]
    public void Load_ReadsTheQueriedSourcesMinimumAndExceptions()
    {
        var setting = Load(Configured).Setting;
        Assert.AreEqual("nuget.org", setting.SourceName);
        Assert.AreEqual(72, setting.MinimumHours);
        CollectionAssert.AreEqual(new[] { "Contoso.*" }, setting.ExceptionPatterns.ToArray());
        Assert.HasCount(1, setting.ConfigFiles);
    }

    [TestMethod]
    public void Load_FromADirectory_ReadsTheConfigurationThatAppliesToIt()
    {
        // The machine's own NuGet configuration applies to every directory, so this one clears it.
        var directory = DirectoryWith("""
            <configuration>
              <packageSources><clear /><add key="Contoso" value="https://contoso.test/nuget/v3/index.json" minPublishAgeHours="24" /></packageSources>
              <disabledPackageSources><clear /></disabledPackageSources>
            </configuration>
            """);
        var project = Directory.CreateDirectory(Path.Combine(directory, "src", "App")).FullName;
        var setting = PublishAgePolicy.Load(project, "https://contoso.test/nuget/v3/index.json/").Setting;
        Assert.AreEqual("Contoso", setting.SourceName);
        Assert.AreEqual(24, setting.MinimumHours);
    }

    [TestMethod]
    [DataRow("<configuration><packageSources>")]
    [DataRow("""<configuration><packageSources><add key="nuget.org" value="https://api.nuget.org/v3/index.json" minPublishAgeHours="soon" /></packageSources></configuration>""")]
    public void Load_FromADirectoryWithABrokenConfiguration_IsRejected(string configuration)
    {
        var directory = DirectoryWith(configuration);
        var error = Assert.ThrowsExactly<InspectionException>(() => PublishAgePolicy.Load(directory));
        Assert.AreEqual("invalid-artifact", error.Code);
        Assert.AreEqual(directory, error.Input);
        Assert.Contains(directory, error.Message); // NuGet names the file.
    }

    [TestMethod]
    [DataRow("https://api.nuget.org/v3/index.json/")]
    [DataRow("https://API.NuGet.org/v3/index.json")]
    public void Load_FindsTheSourceWhateverTheCaseOrTrailingSlashOfItsUrl(string url)
    {
        var setting = Load($"""
            <configuration><packageSources><clear /><add key="nuget.org" value="{url}" minPublishAgeHours="72" /></packageSources></configuration>
            """).Setting;
        Assert.AreEqual("nuget.org", setting.SourceName);
        Assert.AreEqual(72, setting.MinimumHours);
    }

    [TestMethod]
    [DataRow("", "Second", 24)]
    [DataRow("""<add key="Second" value="true" />""", "First", 48)]
    public void Load_TakesTheSmallestMinimumOfTheEnabledSourcesWithTheUrl(string disabled, string name, int hours)
    {
        var setting = Load($"""
            <configuration>
              <packageSources>
                <clear />
                <add key="First" value="https://api.nuget.org/v3/index.json" minPublishAgeHours="48" />
                <add key="Second" value="https://api.nuget.org/v3/index.json" minPublishAgeHours="24" />
                <add key="Third" value="https://api.nuget.org/v3/index.json" minPublishAgeHours="72" />
              </packageSources>
              <disabledPackageSources>{disabled}</disabledPackageSources>
            </configuration>
            """).Setting;
        Assert.AreEqual(name, setting.SourceName);
        Assert.AreEqual(hours, setting.MinimumHours);
    }

    [TestMethod]
    [DataRow("2026-11-22T12:00:00+00:00", "younger-than-minimum", 24.0)]
    [DataRow("2026-11-20T12:00:00+00:00", "old-enough", 72.0)]
    [DataRow("2026-11-10T22:44:01.41+00:00", "old-enough", 301.2)]
    public void Check_ComparesTheRegistrationPublishDateWithTheMinimum(string published, string result, double age)
    {
        var check = Load(Configured).Check("Example", published, CollectedAt);
        Assert.AreEqual(result, check.Result);
        Assert.AreEqual(age, check.AgeHours);
        Assert.AreEqual(72, check.MinimumHours);
    }

    [TestMethod]
    [DoNotParallelize] // Sets the time zone of this process, which other tests would read.
    public void Check_ReadsAPublishDateWithoutATimeZoneAsUtc()
    {
        // On a machine in UTC a date read as local time gives the same age, so this sets another zone.
        // Windows does not read TZ: there the test proves this only outside UTC.
        var zone = Environment.GetEnvironmentVariable("TZ");
        Environment.SetEnvironmentVariable("TZ", "Asia/Tokyo");
        TimeZoneInfo.ClearCachedData();
        try
        {
            Assert.AreEqual(24.0, Load(Configured).Check("Example", "2026-11-22T12:00:00", CollectedAt).AgeHours);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", zone);
            TimeZoneInfo.ClearCachedData();
        }
    }

    [TestMethod]
    public void Check_ExceptionsAndMissingDatesAreNamedNotGuessed()
    {
        var policy = Load(Configured);
        var excepted = policy.Check("contoso.library", "2026-11-23T11:00:00+00:00", CollectedAt);
        Assert.AreEqual("excepted", excepted.Result);
        Assert.AreEqual("Contoso.*", excepted.ExceptionPattern);
        Assert.IsNull(excepted.AgeHours);
        Assert.AreEqual("publish-date-missing", policy.Check("Example", null, CollectedAt).Result);
    }

    [TestMethod]
    public void Load_ReadsTheLargestMinimumNuGetAccepts()
    {
        // NuGet accepts whole hours up to TimeSpan.MaxValue.TotalHours, 256204778, and rejects more.
        var policy = Load("""
            <configuration><packageSources><clear /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" minPublishAgeHours="256204778" /></packageSources></configuration>
            """);
        Assert.AreEqual(256_204_778, policy.Setting.MinimumHours);
        Assert.AreEqual("younger-than-minimum", policy.Check("Example", "2026-11-10T00:00:00+00:00", CollectedAt).Result);
    }

    [TestMethod]
    public void Check_WithoutAMinimumOrWithoutTheSource_SaysSo()
    {
        var unset = Load("""
            <configuration><packageSources><clear /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources></configuration>
            """);
        Assert.AreEqual("no-minimum", unset.Check("Example", "2026-11-23T11:00:00+00:00", CollectedAt).Result);
        var absent = Load("""
            <configuration><packageSources><clear /><add key="Contoso" value="https://contoso.test/nuget/v3/index.json" minPublishAgeHours="24" /></packageSources></configuration>
            """);
        Assert.IsNull(absent.Setting.SourceName);
        Assert.AreEqual("source-not-configured", absent.Check("Example", "2026-11-23T11:00:00+00:00", CollectedAt).Result);
        StringAssert.Contains(CliApplication.DescribeMinimumPublishAge(absent.Setting), "not an enabled package source");
    }

    [TestMethod]
    public void DescribeMinimumPublishAge_NamesTheSourceItsHoursAndTheExceptions()
    {
        var setting = new PublishAgeSetting(PublishAgePolicy.NuGetOrg, "nuget.org", 72, ["Contoso.*", "Example.Tools"], []);
        Assert.AreEqual("Minimum publish age for https://api.nuget.org/v3/index.json (source 'nuget.org'): 72 h; exceptions: Contoso.*, Example.Tools.",
            CliApplication.DescribeMinimumPublishAge(setting));
        Assert.AreEqual("Minimum publish age for https://api.nuget.org/v3/index.json (source 'nuget.org'): 72 h.",
            CliApplication.DescribeMinimumPublishAge(new PublishAgeSetting(setting.Source, setting.SourceName, setting.MinimumHours, [], setting.ConfigFiles)));
    }

    [TestMethod]
    public void Summarize_ChecksOnlyNewerCandidatesAndCountsYoungOnes()
    {
        using var report = JsonDocument.Parse("""
            {
              "collectedAt": "2026-11-23T12:00:00+00:00",
              "packages": [
                { "package": "Young", "current": "1.0.0", "direct": true, "status": "catalogued",
                  "catalog": { "selected": "2.0.0", "selection": "stable" }, "selectedPublished": "2026-11-23T00:00:00+00:00" },
                { "package": "Aged", "current": "1.0.0", "direct": true, "status": "catalogued",
                  "catalog": { "selected": "2.0.0", "selection": "stable" }, "selectedPublished": "2026-11-10T00:00:00+00:00" },
                { "package": "Settled", "current": "1.0.0", "direct": false, "status": "catalogued",
                  "catalog": { "selected": "1.0.0", "selection": "current" } }
              ]
            }
            """);
        var summary = CliApplication.Summarize("/repo", "/repo/report.json", "/repo/review", report.RootElement, Load(Configured));
        Assert.AreEqual(2, summary.UpdateCount);
        Assert.AreEqual(1, summary.YoungerThanMinimumCount);
        Assert.AreEqual(12.0, summary.Packages.Single(p => p.Package == "Young").PublishAge!.AgeHours);
        Assert.IsNull(summary.Packages.Single(p => p.Package == "Settled").PublishAge);
        Assert.AreEqual(72, summary.MinimumPublishAge.MinimumHours);
    }

    [TestMethod]
    public void Summarize_CountsFailedPackagesAndIncompleteSourcesAsFailures()
    {
        using var report = JsonDocument.Parse("""
            {
              "collectedAt": "2026-11-23T12:00:00+00:00",
              "packages": [
                { "package": "Broken", "current": "1.0.0", "direct": true, "status": "failed", "error": "HTTP 503" },
                { "package": "Sourceless", "current": "1.0.0", "direct": true, "status": "incomplete-source",
                  "catalog": { "selected": "1.0.0", "selection": "current" } },
                { "package": "Complete", "current": "1.0.0", "direct": true, "status": "collected",
                  "catalog": { "selected": "1.0.0", "selection": "current" } }
              ]
            }
            """);
        var summary = CliApplication.Summarize("/repo", "/repo/report.json", "/repo/review", report.RootElement, Load(Configured));
        Assert.AreEqual(2, summary.FailureCount);
        Assert.AreEqual("HTTP 503", summary.Packages.Single(p => p.Package == "Broken").Error);
    }
}
