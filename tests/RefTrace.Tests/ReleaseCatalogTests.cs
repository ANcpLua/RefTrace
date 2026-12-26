using System.Runtime.CompilerServices;
using System.Text;
using RefTrace.Core;

namespace RefTrace.Tests;

[TestClass]
public sealed class ReleaseCatalogTests
{
    [TestMethod]
    public void ReleaseDecision_DefaultCannotMasqueradeAsAValidChoice()
    {
        Assert.ThrowsExactly<SwitchExpressionException>(() => _ = default(ReleaseDecision).Version);
        Assert.ThrowsExactly<SwitchExpressionException>(() => _ = default(ReleaseDecision).Reason);
    }

    [TestMethod]
    public void Read_NumericPrereleaseIdentifiers_UsesNuGetOrdering()
    {
        using var stream = new MemoryStream("""
            {"versions":["2.0.0-rc.9","1.9.0","2.0.0-rc.10"]}
            """u8.ToArray());
        var report = ReleaseCatalog.Read(stream, "index.json", "2.0.0-rc.9");
        Assert.AreEqual("2.0.0-rc.10", report.Selected);
        Assert.AreEqual("1.9.0", report.LatestStable);
        Assert.AreEqual("newer-prerelease", report.Selection);
        Assert.IsTrue(stream.CanRead);
    }

    // One rule for `ref versions`, `ref review` and `ref outdated`, the one of `dotnet list package --outdated`.
    [TestMethod]
    [DataRow("1.9.0", false, "1.9.0", "current")]
    [DataRow("1.8.0", false, "1.9.0", "newer-stable")]
    [DataRow("1.9.0", true, "2.0.0-rc.10", "newer-prerelease")]
    [DataRow("1.9.1-beta.1", false, "2.0.0-rc.10", "newer-prerelease")]
    public void Read_AStableVersionIsComparedWithStableReleasesAndAPrereleaseWithPrereleasesToo(string current, bool prerelease, string selected, string selection)
    {
        using var stream = new MemoryStream("""{"versions":["2.0.0-rc.9","1.9.0","2.0.0-rc.10"]}"""u8.ToArray());
        var report = ReleaseCatalog.Read(stream, "index.json", current, prerelease);
        Assert.AreEqual((selected, selection), (report.Selected, report.Selection));
        Assert.AreEqual(("1.9.0", "2.0.0-rc.10"), (report.LatestStable, report.LatestPrerelease));
    }

    [TestMethod]
    public void Versions_OrderByNuGetsRules()
    {
        string[] ordered = ["1.0.0-beta.2", "1.0.0-beta.10", "1.0.0-rc.1", "1.0.0", "2026.3.0.2", "2026.3.1", "2026.10"];
        CollectionAssert.AreEqual(ordered, ordered.Reverse().Order(Comparer<string>.Create(ReleaseCatalog.Compare)).ToArray());
        Assert.AreEqual(0, ReleaseCatalog.Compare("1.0", "1.0.0.0"));
        Assert.IsLessThan(0, ReleaseCatalog.Compare("not a version", "0.0.1"));
        Assert.AreEqual("4.5.3", ReleaseCatalog.Newest(["4.5.3", "4.6.0-preview.1", "4.5.2", "junk"], "4.5.2"));
        Assert.AreEqual("4.6.0-preview.1", ReleaseCatalog.Newest(["4.5.3", "4.6.0-preview.1"], "4.5.2", prerelease: true));
        Assert.AreEqual("4.6.0-preview.1", ReleaseCatalog.Newest(["4.5.3", "4.6.0-preview.1"], "4.6.0-alpha"));
        Assert.IsNull(ReleaseCatalog.Newest(["5.0.0-rc.1"], "4.5.2"));
        Assert.IsNull(ReleaseCatalog.Newest(["5.0.0"], "floating"));
        // The newest listed version, also when it is older than the current one: Compare says which way the step goes.
        Assert.AreEqual("1.0.0", ReleaseCatalog.Newest(["1.0.0"], "2.0.0"));
        Assert.IsTrue(ReleaseCatalog.IsPrerelease("1.0.0-rc.1+build"));
        Assert.IsFalse(ReleaseCatalog.IsPrerelease("1.0.0+build-7"));
    }

    [TestMethod]
    [DataRow("2.8.26", "3.0.10", "major")]
    [DataRow("13.0.1", "13.1.0", "minor")]
    [DataRow("13.0.1", "13.0.4", "patch")]
    [DataRow("2026.3.0.2", "2026.3.1", "patch")]
    [DataRow("2026.3.0.1", "2026.3.0.2", "revision")]
    [DataRow("1.0.0-beta.1", "1.0.0", "prerelease")]
    public void Step_NamesTheSizeOfTheUpdate(string current, string latest, string step)
        => Assert.AreEqual(step, ReleaseCatalog.Step(current, latest));

    [TestMethod]
    [DataRow("[]", "2.0.0", "current")]
    [DataRow("[\"1.0.0-preview.1\",\"2.0.0\"]", "2.0.0", "current")]
    [DataRow("[\"2.0.0-rc.2\",\"2.0.0\"]", "2.0.0-rc.2", "newer-stable")]
    public void Read_OldPreviewsNeverDowngradeCurrent(string versions, string current, string selection)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"versions\":" + versions + "}"));
        var report = ReleaseCatalog.Read(stream, "index.json", current);
        Assert.AreEqual("2.0.0", report.Selected);
        Assert.AreEqual(selection, report.Selection);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("[]")]
    [DataRow("null")]
    [DataRow("{\"versions\":[12]}")]
    [DataRow("{\"versions\":[\"invalid\"]}")]
    public void Read_InvalidCatalog_IsRejected(string json)
    {
        Assert.ThrowsExactly<InspectionException>(() =>
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            ReleaseCatalog.Read(stream, "invalid.json", "1.0.0");
        });
    }
}
