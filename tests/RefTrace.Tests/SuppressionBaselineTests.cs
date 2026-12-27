using RefTrace.Build;
using RefTrace.Cli;
using RefTrace.Core;
using RefTrace.Metadata;

namespace RefTrace.Tests;

// What `ref suppressions` compares with the default branch, against a real Git repository and without a build.
[TestClass]
public sealed class SuppressionBaselineTests(TestContext context)
{
    private async Task Git(string root, params string[] arguments)
    {
        var result = await ProcessCapture.RunAsync("git", ["-c", "user.name=RefTrace", "-c", "user.email=reftrace@example.invalid", "-c", "commit.gpgsign=false", .. arguments],
            root, TimeSpan.FromMinutes(1), context.CancellationToken);
        Assert.AreEqual(0, result.ExitCode, result.Error);
    }

    [TestMethod]
    public async Task AFileWhoseNameAtTheMergeBaseIsTooLongToStat_KeepsItsSuppressions()
    {
        var root = PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "baseline-" + Guid.NewGuid().ToString("N"))).FullName);
        // `<commit>:<folder>/Old.cs` names no file, but `git show` stats it as one: past 255 bytes in one part on Linux
        // and macOS, and past 260 characters of the whole path on Windows, Git dies with "Filename too long". The file
        // itself stays short enough for Git on Windows to add it.
        var length = OperatingSystem.IsWindows() ? 240 - root.Length - "/Old.cs".Length - 1 : 230;
        if (length < 1) Assert.Inconclusive($"The test folder {root} leaves no room for the folder name below Windows' 260 characters.");
        var folder = new string('f', length);
        Directory.CreateDirectory(Path.Combine(root, folder));
        var file = Path.Combine(root, folder, "Old.cs");
        await File.WriteAllTextAsync(file, "namespace Lib;\n\n#pragma warning disable CS0169\nclass Old { }\n", context.CancellationToken);
        await Git(root, "init", "-q", "-b", "main");
        await Git(root, "add", "-A");
        await Git(root, "commit", "-q", "--no-verify", "-m", "base");
        await Git(root, "checkout", "-q", "-b", "work");
        // The branch changes the file around the suppression, so the file is one to compare.
        await File.AppendAllTextAsync(file, "class Added { }\n", context.CancellationToken);
        var shown = $"{folder}/Old.cs";
        var current = SourceSuppressions.Read(shown, await File.ReadAllTextAsync(file, context.CancellationToken)).Suppressions;

        var compared = await SuppressionBaseline.CompareAsync(root, current,
            (executable, arguments, directory, timeout) => ProcessCapture.RunAsync(executable, arguments, directory, timeout, context.CancellationToken));

        Assert.IsNull(compared.Problem);
        Assert.AreEqual("main", compared.Base?.Ref);
        Assert.AreEqual(1, current.Count);
        Assert.IsEmpty(compared.New, string.Join(", ", compared.New.Select(item => $"{item.Key.Path}:{item.Key.Line} {item.Key.Id} {item.Value}")));
    }

    [TestMethod]
    public async Task Baseline_HandlesCustomGlobalConfig_PlusPlusDiffLines_AddedFilesAndAcceptedPackages()
    {
        var root = PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "baseline-edge-" + Guid.NewGuid().ToString("N"))).FullName);
        var customConfig = Path.Combine(root, "custom.globalconfig");
        var diffFile = Path.Combine(root, "Counter.cs");
        var deletedFile = Path.Combine(root, "old", "Helper.cs");
        var acceptedFile = Path.Combine(root, ProjectSuppressions.AcceptedFile);
        Directory.CreateDirectory(Path.GetDirectoryName(deletedFile)!);

        await File.WriteAllTextAsync(customConfig, "is_global = true\n# existing\ndotnet_diagnostic.CA1000.severity = none\n", context.CancellationToken);
        await File.WriteAllTextAsync(diffFile, "class Counter\n{\n    void M(int count)\n    {\n        _ = count;\n    }\n    void Old()\n    {\n#pragma warning disable CS0168\n        int x;\n#pragma warning restore CS0168\n    }\n}\n", context.CancellationToken);
        await File.WriteAllTextAsync(deletedFile, "#pragma warning disable CS0168\nclass OldHelper { }\n", context.CancellationToken);
        await File.WriteAllTextAsync(acceptedFile, """
            {
              "accepted": [
                { "code": "CS0168", "package": "PkgA", "version": "1.0.0", "reason": "same" }
              ]
            }
            """, context.CancellationToken);

        await Git(root, "init", "-q", "-b", "main");
        await Git(root, "add", "-A");
        await Git(root, "commit", "-q", "--no-verify", "-m", "base");
        await Git(root, "checkout", "-q", "-b", "work");

        // 1. Touch custom.globalconfig with a trailing comment: pre-existing rule must NOT become new.
        await File.AppendAllTextAsync(customConfig, "# harmless comment\n", context.CancellationToken);

        // 2. Add a line starting with `++ ` (produces `+++ count;` in unified diff) above a NEW duplicate pragma.
        await File.WriteAllTextAsync(diffFile, "class Counter\n{\n    void M(int count)\n    {\n++ count;\n#pragma warning disable CS0168\n        int freshVar;\n#pragma warning restore CS0168\n    }\n    void Old()\n    {\n#pragma warning disable CS0168\n        int x;\n#pragma warning restore CS0168\n    }\n}\n", context.CancellationToken);

        // 3. Delete old/Helper.cs and git-add a genuinely different newdir/Helper.cs with same basename (<50% similar so git diff -M emits D + A).
        File.Delete(deletedFile);
        var addedFile = Path.Combine(root, "newdir", "Helper.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(addedFile)!);
        await File.WriteAllTextAsync(addedFile, """
            namespace BrandNew;

            public sealed class CompletelyDifferentHelper
            {
                public int First { get; }
                public int Second { get; }
                public int Third { get; }
            #pragma warning disable CS0168
                public void Run() { int unusedLocal; }
            #pragma warning restore CS0168
            }
            """, context.CancellationToken);
        await Git(root, "rm", "-q", "old/Helper.cs");
        await Git(root, "add", "newdir/Helper.cs");

        // 4. Replace PkgA with PkgB in accepted-warnings.json with same code, version, and reason.
        await File.WriteAllTextAsync(acceptedFile, """
            {
              "accepted": [
                { "code": "CS0168", "package": "PkgB", "version": "1.0.0", "reason": "same" }
              ]
            }
            """, context.CancellationToken);

        List<Suppression> current = [];
        var configText = await File.ReadAllTextAsync(customConfig, context.CancellationToken);
        var configLines = configText.ReplaceLineEndings("\n").Split('\n');
        current.AddRange(ProjectSuppressions.Keys(customConfig, configText).Select(key =>
            new Suppression(ProjectSuppressions.EditorConfig, "custom.globalconfig", key.Line, key.Id, configLines[key.Line - 1].Trim())
            {
                Annotation = "existing",
                Section = key.Section
            }));
        current.AddRange(SourceSuppressions.Read("Counter.cs", await File.ReadAllTextAsync(diffFile, context.CancellationToken)).Suppressions);
        current.AddRange(SourceSuppressions.Read("newdir/Helper.cs", await File.ReadAllTextAsync(addedFile, context.CancellationToken)).Suppressions);
        current.AddRange(ProjectSuppressions.AcceptedLines(acceptedFile, root, await File.ReadAllTextAsync(acceptedFile, context.CancellationToken)));

        var compared = await SuppressionBaseline.CompareAsync(root, current,
            (executable, arguments, directory, timeout) => ProcessCapture.RunAsync(executable, arguments, directory, timeout, context.CancellationToken));

        Assert.IsNull(compared.Problem);
        Assert.IsFalse(compared.New.Keys.Any(s => s.Path == "custom.globalconfig"),
            "Existing suppression in custom.globalconfig must not be flagged as new.");
        var newCounter = Assert.ContainsSingle(compared.New.Where(kv => kv.Key.Path == "Counter.cs"));
        Assert.AreEqual(6, newCounter.Key.Line, "Line starting with `++ ` must not break hunk parsing and blame the pre-existing pragma.");
        Assert.AreEqual(SuppressionBaseline.Added, newCounter.Value);
        Assert.IsTrue(compared.New.Keys.Any(s => s.Path == "newdir/Helper.cs"),
            "Explicitly git-added file with same basename as a deleted file must still be treated as new.");
        Assert.IsTrue(compared.New.Keys.Any(s => s.Path == ProjectSuppressions.AcceptedFile && s.Package == "PkgB"),
            "Changing package in accepted-warnings.json must count as a new acceptance.");
    }

    [TestMethod]
    public void IssueTrackers_AssemblyUsage_And_TerminalRenderer_EdgeCases()
    {
        var ghApi = IssueTrackers.ApiOf("https://github.com/ANcpLua/RefTrace/issues/1")!;
        Assert.IsTrue(IssueTrackers.IsClosed(ghApi, """{"state":"closed"}"""));
        Assert.IsFalse(IssueTrackers.IsClosed(ghApi, """{"state":"open"}"""));
        Assert.ThrowsExactly<InspectionException>(() => IssueTrackers.IsClosed(ghApi, """{"state":"archived"}"""));

        var ytApi = IssueTrackers.ApiOf("https://youtrack.jetbrains.com/issue/RSRP-12345")!;
        Assert.IsTrue(IssueTrackers.IsClosed(ytApi, """{"resolved":1700000000000}"""));
        Assert.IsFalse(IssueTrackers.IsClosed(ytApi, """{"resolved":null}"""));
        Assert.ThrowsExactly<InspectionException>(() => IssueTrackers.IsClosed(ytApi, """{"resolved":true}"""));

        // AssemblyUsageInspector.ReadAssembly reuses its open PEReader without rewinding to byte 0.
        var dllBytes = File.ReadAllBytes(typeof(SuppressionBaseline).Assembly.Location);
        var prefixed = new byte[16 + dllBytes.Length];
        Buffer.BlockCopy(dllBytes, 0, prefixed, 16, dllBytes.Length);
        using var offsetStream = new MemoryStream(prefixed, writable: false);
        offsetStream.Position = 16;
        var usage = AssemblyUsageInspector.ReadAssembly(offsetStream, "RefTrace.Build.dll");
        Assert.AreEqual("RefTrace.Build", usage.AssemblyName);

        // TerminalRenderer discloses truncation when >40 AOT annotations exist.
        var manyAnnotations = Enumerable.Range(1, 45)
            .Select(i => new CompatibilityAnnotation($"Type{i}", "RequiresUnreferencedCodeAttribute", [], ""))
            .ToArray();
        var aotReport = new AotInspectionReport(
            "Sample.dll", "Sample", "IL", true, true, manyAnnotations,
            new ReflectionReport("Sample.dll", "Sample", "1", 1, "IL", [], []),
            []);
        using var writer = new StringWriter();
        TerminalRenderer.Render("aot", aotReport, writer);
        Assert.Contains("Showing 40 of 45 compatibility annotations", writer.ToString(), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Baseline_PreservesExistingNoWarnInFsprojAndVbproj()
    {
        var root = PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "baseline-fsvb-" + Guid.NewGuid().ToString("N"))).FullName);
        var fsproj = Path.Combine(root, "Lib.fsproj");
        var vbproj = Path.Combine(root, "Legacy.vbproj");
        await File.WriteAllTextAsync(fsproj, "<Project><PropertyGroup><NoWarn>FS0025</NoWarn></PropertyGroup></Project>\n", context.CancellationToken);
        await File.WriteAllTextAsync(vbproj, "<Project><PropertyGroup><NoWarn>BC42016</NoWarn></PropertyGroup></Project>\n", context.CancellationToken);
        await Git(root, "init", "-q", "-b", "main");
        await Git(root, "add", "-A");
        await Git(root, "commit", "-q", "--no-verify", "-m", "base");
        await Git(root, "checkout", "-q", "-b", "work");
        await File.AppendAllTextAsync(fsproj, "<!-- touched -->\n", context.CancellationToken);
        await File.AppendAllTextAsync(vbproj, "<!-- touched -->\n", context.CancellationToken);

        List<Suppression> current = [.. ProjectSuppressions.NoWarnEntries(fsproj, root), .. ProjectSuppressions.NoWarnEntries(vbproj, root)];
        var compared = await SuppressionBaseline.CompareAsync(root, current,
            (executable, arguments, directory, timeout) => ProcessCapture.RunAsync(executable, arguments, directory, timeout, context.CancellationToken));

        Assert.IsNull(compared.Problem);
        Assert.HasCount(2, current);
        Assert.IsEmpty(compared.New, string.Join(", ", compared.New.Select(item => $"{item.Key.Path}:{item.Key.Id}")));
    }
}
