using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using RefTrace.Cli;
using RefTrace.Core;
using RefTrace.EffectsFixture;
using RefTrace.Metadata;

namespace RefTrace.Tests;

[TestClass]
public sealed class DiffTests(TestContext context)
{
    private static readonly string s_fixture = typeof(EffectsAttribute).Assembly.Location;

    private static string OrdersPath(string version)
    {
        var configuration = Path.GetFileName(Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar))!;
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "RefTrace.EffectsSinceFixture." + version, configuration, "RefTrace.EffectsSince.dll"));
    }

    private string TempDir()
    {
        var dir = Path.Combine(context.TestTempDirectory!, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task<(int Exit, string Output, string Error)> RunWithInputAsync(
        TestContext context,
        string? stdinText,
        bool interactive,
        params string[] args)
    {
        await using var output = new StringWriter();
        await using var error = new StringWriter();
        using var input = new StringReader(stdinText ?? "");
        var exit = await CliApplication.RunAsync(args, output, error, null, context.CancellationToken, null, input, interactive);
        return (exit, output.ToString(), error.ToString());
    }

    [TestMethod]
    public void Parse_TwoPathsWithTrailingText_IgnoresProseAndSatelliteFolderWords()
    {
        var root = TempDir();
        var file1 = Path.Combine(root, "post.md");
        var dir2 = Path.Combine(root, "clip-dir");
        Directory.CreateDirectory(dir2);
        File.WriteAllText(file1, "a");

        var parsed = DiffInputParser.Parse($"{file1} {dir2} Routine,What it does");
        CollectionAssert.AreEqual(new[] { Path.GetFullPath(file1), Path.GetFullPath(dir2) }, parsed.Paths.ToArray());
        CollectionAssert.AreEqual(new[] { "Routine,What", "it", "does" }, parsed.IgnoredTokens.ToArray());
    }

    [TestMethod]
    [DataRow("'{spaceFile1}' \"{spaceFile2}\"", 0, DisplayName = "quoted_single_and_double")]
    [DataRow("{escaped1} {escaped2} extra", 1, DisplayName = "drag_drop_escaped_spaces")]
    [DataRow("{spaceFile1} {spaceFile2} trailing", 1, DisplayName = "unquoted_paths_with_spaces")]
    public void Parse_PathsWithSpaces_ResolvesBothFiles(string template, int expectedIgnored)
    {
        var root = TempDir();
        var spaceDir = Path.Combine(root, "my folder");
        var spaceFile1 = Path.Combine(spaceDir, "old build.dll");
        var spaceFile2 = Path.Combine(spaceDir, "new build.dll");
        Directory.CreateDirectory(spaceDir);
        File.WriteAllText(spaceFile1, "1");
        File.WriteAllText(spaceFile2, "2");

        var raw = template
            .Replace("{spaceFile1}", spaceFile1, StringComparison.Ordinal)
            .Replace("{spaceFile2}", spaceFile2, StringComparison.Ordinal)
            .Replace("{escaped1}", spaceFile1.Replace(" ", "\\ ", StringComparison.Ordinal), StringComparison.Ordinal)
            .Replace("{escaped2}", spaceFile2.Replace(" ", "\\ ", StringComparison.Ordinal), StringComparison.Ordinal);

        var parsed = DiffInputParser.Parse(raw);
        CollectionAssert.AreEqual(new[] { Path.GetFullPath(spaceFile1), Path.GetFullPath(spaceFile2) }, parsed.Paths.ToArray());
        Assert.HasCount(expectedIgnored, parsed.IgnoredTokens, string.Join("|", parsed.IgnoredTokens));
    }

    [TestMethod]
    [DataRow("{file1}, {file2};", 2, 0)]
    [DataRow("{file1} ignored word", 1, 2)]
    [DataRow("nope.dll still_nope.dll", 0, 2)]
    [DataRow("{file1} {file1}", 2, 0)]
    public void Parse_CountsResolvedAndIgnoredTokens(string template, int expectedPaths, int expectedIgnored)
    {
        var root = TempDir();
        var file1 = Path.Combine(root, "post.md");
        var file2 = Path.Combine(root, "other.md");
        File.WriteAllText(file1, "a");
        File.WriteAllText(file2, "b");

        var raw = template
            .Replace("{file1}", file1, StringComparison.Ordinal)
            .Replace("{file2}", file2, StringComparison.Ordinal);

        var parsed = DiffInputParser.Parse(raw);
        Assert.HasCount(expectedPaths, parsed.Paths);
        Assert.HasCount(expectedIgnored, parsed.IgnoredTokens, string.Join("|", parsed.IgnoredTokens));
    }

    [TestMethod]
    [DataRow("Ns.Type.M(Microsoft.CodeAnalysis.IOperation)", "Ns.Type.M(IOperation)")]
    [DataRow("Ns.Type.M(System.Collections.Generic.Dictionary<System.String, System.Int32>)", "Ns.Type.M(Dictionary<String, Int32>)")]
    [DataRow("Ns.Type.M(System.Collections.Generic.IReadOnlyList`1)", "Ns.Type.M(IReadOnlyList`1)")]
    [DataRow("Ns.Type.M()", "Ns.Type.M()")]
    [DataRow("Ns.Type.M(<1>:!!0,System.Int32)", "Ns.Type.M`1(!!0,Int32)")]
    [DataRow("Ns.Type.M(<2>:)", "Ns.Type.M`2()")]
    public void ShortenParameters_StripsParameterNamespacesOnly(string input, string expected)
        => Assert.AreEqual(expected, DiffText.ShortenParameters(input));

    [TestMethod]
    public void Parse_ExpandsTildeAgainstProvidedHome()
    {
        var fakeHome = TempDir();
        var target = Path.Combine(fakeHome, "sample.dll");
        File.WriteAllText(target, "x");
        var parsed = DiffInputParser.Parse("~/sample.dll ~/sample.dll", homeDirectory: fakeHome);
        Assert.HasCount(2, parsed.Paths);
        Assert.AreEqual(Path.GetFullPath(target), parsed.Paths.AsSpan()[0]);
    }

    [TestMethod]
    public async Task Interactive_SinglePasteWithBothPathsAndTrailingText_RunsDiff()
    {
        var root = TempDir();
        var a = Path.Combine(root, "a.md");
        var b = Path.Combine(root, "b.md");
        await File.WriteAllTextAsync(a, "hello\n", context.CancellationToken);
        await File.WriteAllTextAsync(b, "world\n", context.CancellationToken);

        var result = await RunWithInputAsync(context, $"{a} {b} Routine,What it does\n", interactive: true, "diff", "--plain");
        Assert.AreEqual(0, result.Exit, result.Error);
        Assert.Contains("Paste old and new path: ", result.Error);
        Assert.DoesNotContain("New path (old:", result.Error);
        Assert.Contains($"Before: {Path.GetFullPath(a)}", result.Output);
        Assert.Contains($"After:  {Path.GetFullPath(b)}", result.Output);
        Assert.Contains("Ignored input: Routine,What it does", result.Output);
        Assert.Contains("-hello", result.Output);
        Assert.Contains("+world", result.Output);
    }

    [TestMethod]
    public async Task Interactive_SinglePathInFirstPaste_PromptsForSecond()
    {
        var root = TempDir();
        var a = Path.Combine(root, "a.md");
        var b = Path.Combine(root, "b.md");
        await File.WriteAllTextAsync(a, "one\n", context.CancellationToken);
        await File.WriteAllTextAsync(b, "two\n", context.CancellationToken);

        var result = await RunWithInputAsync(context, $"{a}\n{b}\n", interactive: true, "dif", "--plain");
        Assert.AreEqual(0, result.Exit, result.Error);
        Assert.Contains("New path (old:", result.Error);
        Assert.Contains("-one", result.Output);
        Assert.Contains("+two", result.Output);
    }

    [TestMethod]
    public async Task NonInteractive_WithFewerThanTwoPaths_Exits2()
    {
        var missingBoth = await RunWithInputAsync(context, "", interactive: false, "diff", "--json");
        Assert.AreEqual(2, missingBoth.Exit);
        using var json = JsonDocument.Parse(missingBoth.Output);
        Assert.AreEqual("error", json.RootElement.GetProperty("kind").GetString());

        var missingSecond = await RunWithInputAsync(context, "", interactive: false, "dif", s_fixture, "--json");
        Assert.AreEqual(2, missingSecond.Exit);
    }

    [TestMethod]
    public async Task DifAlias_MatchesDiffOutputAndJsonContract()
    {
        var oldDll = OrdersPath("Old");
        var newDll = OrdersPath("New");
        var viaDiff = await Fixtures.RunCliAsync(context, "diff", oldDll, newDll, "--json");
        var viaDif = await Fixtures.RunCliAsync(context, "dif", oldDll, newDll, "--json");
        Assert.AreEqual(0, viaDiff.Exit, viaDiff.Error);
        Assert.AreEqual(0, viaDif.Exit, viaDif.Error);
        Assert.AreEqual(viaDiff.Output, viaDif.Output);

        using var doc = JsonDocument.Parse(viaDiff.Output);
        Assert.AreEqual(2, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual("diff", doc.RootElement.GetProperty("kind").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.AreEqual("assembly", data.GetProperty("mode").GetString());
        Assert.AreEqual(DiffInspector.NormalizedIlStatus, data.GetProperty("methodBodyDiffStatus").GetString());
        Assert.AreEqual(Path.GetFullPath(oldDll), data.GetProperty("before").GetProperty("path").GetString());
        Assert.AreEqual(Path.GetFullPath(newDll), data.GetProperty("after").GetProperty("path").GetString());
        Assert.IsTrue(data.GetProperty("before").TryGetProperty("isDebugBuild", out _));

        var asm = data.GetProperty("assemblies")[0];
        Assert.IsFalse(asm.GetProperty("identicalBytes").GetBoolean());
        Assert.IsGreaterThan(0, asm.GetProperty("apiChanges").GetArrayLength());
        var effectChanges = asm.GetProperty("effectChanges").EnumerateArray().ToArray();
        Assert.IsGreaterThan(0, effectChanges.Length);
        Assert.IsFalse(effectChanges.Any(e => (e.GetProperty("signature").GetString() ?? "").Contains("__Local.Log", StringComparison.Ordinal)),
            "Identical file-local type across two builds must not show up as added/removed.");
        Assert.AreEqual(JsonValueKind.Array, asm.GetProperty("addedMethods").ValueKind);
        Assert.AreEqual(JsonValueKind.Array, asm.GetProperty("removedMethods").ValueKind);
        Assert.AreEqual(JsonValueKind.Array, asm.GetProperty("changedMethods").ValueKind);
    }

    [TestMethod]
    public async Task SameAssembly_ReportsIdenticalBytesAndEmptyDiff()
    {
        var result = await Fixtures.RunCliAsync(context, "diff", s_fixture, s_fixture, "--json");
        Assert.AreEqual(0, result.Exit, result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        var data = doc.RootElement.GetProperty("data");
        Assert.IsTrue(data.GetProperty("isEmpty").GetBoolean());
        Assert.IsTrue(data.GetProperty("assemblies")[0].GetProperty("identicalBytes").GetBoolean());
    }

    [TestMethod]
    public void BuildNotes_FlagsDebugVsReleaseMismatch()
    {
        var notes = DiffInspector.BuildNotes(
            new("old.dll", "assembly", "A", "1.0.0", null, null, null, null, "aaa", IsDebugBuild: true),
            new("new.dll", "assembly", "A", "1.0.0", null, null, null, null, "bbb", IsDebugBuild: false));
        Assert.IsTrue(notes.Any(n => n.Contains("Debug vs Release", StringComparison.Ordinal)));

        var same = DiffInspector.BuildNotes(
            new("old.dll", "assembly", "A", "1.0.0", null, null, null, null, "aaa", IsDebugBuild: false),
            new("new.dll", "assembly", "A", "1.0.0", null, null, null, null, "bbb", IsDebugBuild: false));
        Assert.IsFalse(same.Any(n => n.Contains("Debug vs Release", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task PackageDiff_ComparesMetadataDependenciesFilesAndSharedFrameworkAssemblies()
    {
        var root = TempDir();
        var oldBytes = await File.ReadAllBytesAsync(OrdersPath("Old"), context.CancellationToken);
        var newBytes = await File.ReadAllBytesAsync(OrdersPath("New"), context.CancellationToken);
        var oldPkg = Path.Combine(root, "Sample.1.0.0.nupkg");
        var newPkg = Path.Combine(root, "Sample.1.1.0.nupkg");

        WritePackage(oldPkg, "Sample", "1.0.0", "Old description", "tag1",
            [("net10.0", "Dep.A", "1.0.0")],
            [("lib/net10.0/Sample.dll", oldBytes), ("README.md", Encoding.UTF8.GetBytes("v1"))]);
        // New package adds net11.0, so without --framework ref diff must pick the shared net10.0 folder.
        WritePackage(newPkg, "Sample", "1.1.0", "New description", "tag1;tag2",
            [("net10.0", "Dep.A", "2.0.0"), ("net10.0", "Dep.B", "1.0.0")],
            [("lib/net10.0/Sample.dll", newBytes), ("lib/net11.0/Sample.dll", newBytes), ("README.md", Encoding.UTF8.GetBytes("v2")), ("extra.txt", Encoding.UTF8.GetBytes("hi"))]);

        var result = await Fixtures.RunCliAsync(context, "diff", oldPkg, newPkg, "--json");
        Assert.AreEqual(0, result.Exit, result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        var data = doc.RootElement.GetProperty("data");
        Assert.AreEqual("package", data.GetProperty("mode").GetString());
        var pkg = data.GetProperty("package");
        Assert.AreEqual("net10.0", pkg.GetProperty("beforeFramework").GetString());
        Assert.AreEqual("net10.0", pkg.GetProperty("afterFramework").GetString());
        CollectionAssert.Contains(pkg.GetProperty("files").GetProperty("added").EnumerateArray().Select(e => e.GetString()).ToArray(), "extra.txt");
        CollectionAssert.Contains(pkg.GetProperty("files").GetProperty("changed").EnumerateArray().Select(e => e.GetString()).ToArray(), "README.md");
        Assert.IsGreaterThanOrEqualTo(2, pkg.GetProperty("dependencies").GetArrayLength());
        Assert.IsGreaterThanOrEqualTo(3, pkg.GetProperty("metadataChanges").GetArrayLength());
        Assert.HasCount(1, data.GetProperty("assemblies").EnumerateArray().ToArray());
    }

    [TestMethod]
    public async Task PackageDiff_SupportsAnalyzerOnlyPackages()
    {
        var root = TempDir();
        var oldBytes = await File.ReadAllBytesAsync(OrdersPath("Old"), context.CancellationToken);
        var newBytes = await File.ReadAllBytesAsync(OrdersPath("New"), context.CancellationToken);
        var oldPkg = Path.Combine(root, "Gen.1.0.0.nupkg");
        var newPkg = Path.Combine(root, "Gen.1.0.1.nupkg");

        WritePackage(oldPkg, "Gen", "1.0.0", "gen", null, [], [("analyzers/dotnet/cs/Gen.dll", oldBytes)]);
        WritePackage(newPkg, "Gen", "1.0.1", "gen", null, [], [("analyzers/dotnet/cs/Gen.dll", newBytes)]);

        var result = await Fixtures.RunCliAsync(context, "diff", oldPkg, newPkg, "--json");
        Assert.AreEqual(0, result.Exit, result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        Assert.AreEqual("package", doc.RootElement.GetProperty("data").GetProperty("mode").GetString());
        Assert.HasCount(1, doc.RootElement.GetProperty("data").GetProperty("assemblies").EnumerateArray().ToArray());
        Assert.IsFalse(doc.RootElement.GetProperty("data").GetProperty("assemblies")[0].GetProperty("identicalBytes").GetBoolean());
    }

    [TestMethod]
    public async Task PackageDiff_TellsAssembliesOutsideLibApartByTheirFolder()
    {
        var root = TempDir();
        var oldBytes = await File.ReadAllBytesAsync(OrdersPath("Old"), context.CancellationToken);
        var newBytes = await File.ReadAllBytesAsync(OrdersPath("New"), context.CancellationToken);
        var oldPkg = Path.Combine(root, "Gen.1.0.0.nupkg");
        var newPkg = Path.Combine(root, "Gen.1.0.1.nupkg");
        WritePackage(oldPkg, "Gen", "1.0.0", "gen", null, [],
        [
            ("ref/net10.0/Gen.dll", oldBytes), ("lib/net10.0/Gen.dll", oldBytes), ("tools/net10.0/any/Gen.dll", oldBytes), ("analyzers/dotnet/roslyn5.0/cs/Gen.dll", oldBytes),
            ("analyzers/dotnet/roslyn5.6/cs/Gen.dll", oldBytes), ("analyzers/dotnet/roslyn5.6/cs/de/Gen.resources.dll", oldBytes)
        ]);
        WritePackage(newPkg, "Gen", "1.0.1", "gen", null, [],
        [
            ("ref/net10.0/Gen.dll", oldBytes), ("lib/net10.0/Gen.dll", newBytes), ("tools/net10.0/any/Gen.dll", newBytes), ("analyzers/dotnet/roslyn5.0/cs/Gen.dll", oldBytes),
            ("analyzers/dotnet/roslyn5.6/cs/Gen.dll", newBytes), ("analyzers/dotnet/roslyn5.6/cs/de/Gen.resources.dll", newBytes)
        ]);

        var result = await Fixtures.RunCliAsync(context, "diff", oldPkg, newPkg, "--json");

        Assert.AreEqual(0, result.Exit, result.Output);
        using var doc = JsonDocument.Parse(result.Output);
        Assert.AreSequenceEqual(
        [
            "analyzers/dotnet/roslyn5.0/cs/Gen.dll same", "analyzers/dotnet/roslyn5.6/cs/Gen.dll differs", "lib/net10.0/Gen.dll differs", "tools/net10.0/any/Gen.dll differs"
        ], ComparedAssemblies(doc));
    }

    [TestMethod]
    public async Task FolderDiff_ComparesTheAssembliesThatBothFoldersHave()
    {
        var before = Directory.CreateDirectory(Path.Combine(TempDir(), "plugins")).Parent!.FullName;
        var after = Directory.CreateDirectory(Path.Combine(TempDir(), "plugins")).Parent!.FullName;
        File.Copy(OrdersPath("Old"), Path.Combine(before, "App.dll"));
        File.Copy(OrdersPath("New"), Path.Combine(after, "App.dll"));
        File.Copy(OrdersPath("Old"), Path.Combine(before, "plugins", "Same.exe"));
        File.Copy(OrdersPath("Old"), Path.Combine(after, "plugins", "Same.exe"));
        File.Copy(OrdersPath("Old"), Path.Combine(before, "Gone.dll"));
        await File.WriteAllTextAsync(Path.Combine(before, "native.dll"), "machine code", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(after, "native.dll"), "other machine code", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(before, "app.json"), "one\n", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(after, "app.json"), "two\n", context.CancellationToken);

        var result = await Fixtures.RunCliAsync(context, "diff", before, after, "--json");

        Assert.AreEqual(0, result.Exit, result.Output);
        using var doc = JsonDocument.Parse(result.Output);
        Assert.AreSequenceEqual(["App.dll differs", "plugins/Same.exe same"], ComparedAssemblies(doc));
        Assert.Contains("+two", doc.RootElement.GetProperty("data").GetProperty("textDiff").GetString()!);
    }

    // A server against a build: every build has other symbols, and the documentation is longer than all the rest.
    [TestMethod]
    public async Task FolderDiff_LeavesGitTheFilesThatNoAssemblyStandsFor()
    {
        var before = Directory.CreateDirectory(Path.Combine(TempDir(), "früher")).FullName;
        var after = Directory.CreateDirectory(Path.Combine(TempDir(), "für")).FullName;
        Copy("Old", before, "App.dll");
        Copy("New", after, "App.dll");
        Copy("Old", before, "plugins", "App.dll");
        Copy("New", after, "x", "für", "App.dll");
        await WriteAsync("App.xml", "<?xml version=\"1.0\"?>\n<doc>one</doc>\n", "<?xml version=\"1.0\"?>\n<doc>two</doc>\n");
        await WriteAsync("App.pdb", "one\n", "two\n");
        await WriteAsync("app.json", "one\n", "zwölf\n");

        var result = await Fixtures.RunCliAsync(context, "diff", before, after, "--json");

        using var doc = JsonDocument.Parse(result.Output);
        var data = doc.RootElement.GetProperty("data");
        var text = data.GetProperty("textDiff").GetString()!.ReplaceLineEndings("\n");
        Assert.AreEqual("app.json, plugins/App.dll, x/für/App.dll", string.Join(", ", GitFiles(text, before, after)));
        Assert.Contains("+zwölf", text);
        Assert.Contains("Not shown: 2 .pdb and .xml files of the compared assemblies that differ too.", data.GetProperty("notes").EnumerateArray().Select(note => note.GetString()));

        void Copy(string version, params string[] path) => File.Copy(OrdersPath(version), Path.Combine(Directory.CreateDirectory(Path.Combine(path[..^1])).FullName, path[^1]));
        async Task WriteAsync(string name, string old, string now)
        {
            await File.WriteAllTextAsync(Path.Combine(before, name), old, context.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(after, name), now, context.CancellationToken);
        }
    }

    // An .xml beside a DLL can also be a setting, and symbols or documentation that differ beside the same DLL are news.
    [TestMethod]
    [DataRow("New", "App.xml", "<config timeout=\"9\"/>", DisplayName = "a setting beside another DLL")]
    [DataRow("Old", "App.xml", "<doc>two</doc>", DisplayName = "documentation beside the same DLL")]
    [DataRow("Old", "App.pdb", "two", DisplayName = "symbols beside the same DLL")]
    public async Task FolderDiff_ShowsAFileBesideAnAssemblyThatSaysSomething(string version, string name, string text)
    {
        var (before, after) = (TempDir(), TempDir());
        File.Copy(OrdersPath("Old"), Path.Combine(before, "App.dll"));
        File.Copy(OrdersPath(version), Path.Combine(after, "App.dll"));
        await File.WriteAllTextAsync(Path.Combine(before, name), "one\n", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(after, name), text + "\n", context.CancellationToken);

        var result = await Fixtures.RunCliAsync(context, "diff", before, after, "--json");

        using var doc = JsonDocument.Parse(result.Output);
        var data = doc.RootElement.GetProperty("data");
        Assert.AreEqual(name, string.Join(", ", GitFiles(data.GetProperty("textDiff").GetString()!, before, after)));
        Assert.IsFalse(data.GetProperty("isEmpty").GetBoolean());
    }

    // The files that git has a block for, by their path in the folder.
    private static IEnumerable<string> GitFiles(string text, params string[] roots)
        => text.ReplaceLineEndings("\n").Split('\n').Where(line => line.StartsWith("diff --git ", StringComparison.Ordinal))
            .Select(line => roots.Aggregate(line, (rest, root) => rest.Replace(root.Replace('\\', '/').TrimStart('/') + "/", "", StringComparison.Ordinal)).Split(" b/")[^1]);

    [TestMethod]
    public void Render_SaysTheSameChangesOnce()
    {
        var side = new DiffSide("a", "package", "A", "1.0.0", null, null, null, null, "aaa");
        DiffAssemblyResult[] assemblies = [.. new[] { "roslyn5.0/A.dll", "roslyn5.6/A.dll" }.Select(name => new DiffAssemblyResult(name, false, [], [], [], [], ChangedMethods: ["Ns.T.M()"]))];

        var text = DiffText.Render(new("package", side, side, DiffInspector.NormalizedIlStatus, [.. assemblies])).ReplaceLineEndings("\n");

        Assert.EndsWith("Assembly roslyn5.0/A.dll: 1 method\n  method ~ Ns.T.M()\nAssembly roslyn5.6/A.dll: 1 method\n  the same as in roslyn5.0/A.dll", text);
    }

    [TestMethod]
    public async Task FolderDiff_FollowsTheLinkItIsGivenAndSurvivesTheLinksInside()
    {
        var (before, after, current) = (TempDir(), TempDir(), Path.Combine(TempDir(), "current"));
        Directory.CreateSymbolicLink(current, before);
        File.Copy(OrdersPath("Old"), Path.Combine(Directory.CreateDirectory(Path.Combine(before, ".store")).FullName, "App.dll"));
        File.Copy(OrdersPath("New"), Path.Combine(Directory.CreateDirectory(Path.Combine(after, ".store")).FullName, "App.dll"));
        File.CreateSymbolicLink(Path.Combine(before, "Linked.dll"), OrdersPath("Old"));
        File.CreateSymbolicLink(Path.Combine(after, "Linked.dll"), OrdersPath("New"));
        File.CreateSymbolicLink(Path.Combine(before, "Broken.dll"), "nowhere.dll");
        File.CreateSymbolicLink(Path.Combine(after, "Broken.dll"), "nowhere.dll");
        Directory.CreateSymbolicLink(Path.Combine(before, "self"), before);
        Directory.CreateSymbolicLink(Path.Combine(after, "self"), after);
        await File.WriteAllTextAsync(Path.Combine(before, "app.json"), "one\n", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(after, "app.json"), "two\n", context.CancellationToken);

        var result = await Fixtures.RunCliAsync(context, "diff", current, after, "--json");

        Assert.AreEqual(0, result.Exit, result.Output);
        using var doc = JsonDocument.Parse(result.Output);
        Assert.AreSequenceEqual([".store/App.dll differs", "Linked.dll differs"], ComparedAssemblies(doc));
        Assert.Contains("Broken.dll: not compared.", $"{doc.RootElement.GetProperty("data").GetProperty("notes")}");
        var text = doc.RootElement.GetProperty("data").GetProperty("textDiff").GetString()!;
        Assert.Contains("-one\n+two", text.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("deleted file", text);
    }

    [TestMethod]
    public async Task FolderDiff_SaysWhenOneFolderLiesInTheOther()
    {
        var outer = TempDir();
        var inner = Directory.CreateDirectory(Path.Combine(outer, "publish")).FullName;
        await File.WriteAllTextAsync(Path.Combine(inner, "app.json"), "one\n", context.CancellationToken);

        var nested = await Fixtures.RunCliAsync(context, "diff", outer, inner, "--plain");
        var same = await Fixtures.RunCliAsync(context, "diff", outer, outer, "--plain");

        Assert.Contains("Note: One directory lies inside the other", nested.Output);
        Assert.DoesNotContain("lies inside", same.Output);
        Assert.Contains("No differences.", same.Output);
    }

    [TestMethod]
    public void IsEmpty_CountsTheAssembliesAlsoWhenTheTextIsTheSame()
    {
        var side = new DiffSide("a", "directory", "a", null, null, null, null, null, "");
        var changed = new DiffAssemblyResult("App.dll", false, [], [], [], [], ChangedMethods: ["Ns.T.M()"]);

        Assert.IsFalse(new DiffReport("directory", side, side, DiffInspector.NormalizedIlStatus, [changed], TextDiff: "").IsEmpty);
    }

    [TestMethod]
    public async Task FolderDiff_SaysWhichAssemblyItCouldNotRead()
    {
        var (before, after) = (TempDir(), TempDir());
        File.Copy(OrdersPath("Old"), Path.Combine(before, "Native.exe"));
        await File.WriteAllTextAsync(Path.Combine(after, "Native.exe"), "machine code", context.CancellationToken);
        var broken = await File.ReadAllBytesAsync(OrdersPath("New"), context.CancellationToken);
        broken.AsSpan(broken.AsSpan().IndexOf("BSJB"u8) + 32, 64).Fill(0xff);
        File.Copy(OrdersPath("Old"), Path.Combine(before, "App.dll"));
        await File.WriteAllBytesAsync(Path.Combine(after, "App.dll"), broken, context.CancellationToken);

        var result = await Fixtures.RunCliAsync(context, "diff", before, after, "--plain");

        Assert.AreEqual(0, result.Exit, result.Error);
        Assert.Contains("Note: App.dll: not compared.", result.Output);
        Assert.Contains("Note: Native.exe: not compared. Only the old one is managed code.", result.Output);
    }

    private static string[] ComparedAssemblies(JsonDocument report)
        => [.. report.RootElement.GetProperty("data").GetProperty("assemblies").EnumerateArray()
            .Select(a => $"{a.GetProperty("name").GetString()} {(a.GetProperty("identicalBytes").GetBoolean() ? "same" : "differs")}")];

    // In ~/.nuget/packages/<id>/<version> the package lies beside everything in it, and .nupkg.metadata tells that place. A
    // build directory can hold a package too, and there the DLL beside it is what counts.
    [TestMethod]
    [DataRow(".nupkg.metadata", "package: lib/net10.0/Gen.dll same")]
    [DataRow(".nupkg.metadata", "package: lib/net10.0/Gen.dll same", "--framework=net10.0")]
    [DataRow("nothing.special", "directory: Gen.dll differs")]
    public async Task FolderOfTheNuGetCache_IsComparedAsItsPackage(string marker, string expected, params string[] options)
    {
        var (before, after) = (TempDir(), TempDir());
        var assembly = await File.ReadAllBytesAsync(OrdersPath("Old"), context.CancellationToken);
        WritePackage(Path.Combine(before, "gen.1.0.0.nupkg"), "Gen", "1.0.0", "gen", null, [], [("lib/net10.0/Gen.dll", assembly)]);
        WritePackage(Path.Combine(after, "gen.1.0.1.nupkg"), "Gen", "1.0.1", "gen", null, [], [("lib/net10.0/Gen.dll", assembly)]);
        File.Copy(OrdersPath("Old"), Path.Combine(before, "Gen.dll"));
        File.Copy(OrdersPath("New"), Path.Combine(after, "Gen.dll"));
        await File.WriteAllTextAsync(Path.Combine(before, marker), "{}", context.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(after, marker), "{}", context.CancellationToken);

        var result = await Fixtures.RunCliAsync(context, ["diff", before, after, .. options, "--json"]);

        using var doc = JsonDocument.Parse(result.Output);
        Assert.AreEqual(expected, $"{doc.RootElement.GetProperty("data").GetProperty("mode")}: {string.Join(", ", ComparedAssemblies(doc))}");
    }

    [TestMethod]
    [DataRow(DiffInspector.NormalizedIlStatus, "changed Ns.T.Caller(), 2 more", DisplayName = "the other one only calls it")]
    [DataRow(DiffInspector.NotComparedStatus, "changed Ns.T.Caller(), changed Ns.T.Other(), added Ns.T.set_Auto(Int32)", DisplayName = "Debug against Release: nobody knows which changed")]
    public void Render_NamesTheEffectsOfTheMethodsThatChanged(string status, string expected)
    {
        var side = new DiffSide("a.dll", "assembly", "A", "1.0.0", null, null, null, null, "aaa");
        var assembly = new DiffAssemblyResult("A", false, [],
            [new("A", "Ns.T", "Caller", "Ns.T.Caller()", "changed", ["filesystem"], []), new("A", "Ns.T", "Other", "Ns.T.Other()", "changed", ["filesystem"], []),
                new("A", "Ns.T", "set_Auto", "Ns.T.set_Auto(Int32)", "added", ["filesystem"], [])],
            [], [], ChangedMethods: ["Ns.T.Caller()"]);

        var effects = DiffText.Render(new("assembly", side, side, status, [assembly])).ReplaceLineEndings("\n").Split('\n').Where(line => line.StartsWith("  effect", StringComparison.Ordinal));

        Assert.AreEqual(expected, string.Join(", ", effects.Select(line => line.Replace("  effect: ", "", StringComparison.Ordinal).Replace("  effect ", "", StringComparison.Ordinal)
            .Replace(": +filesystem", "", StringComparison.Ordinal).Replace(" in members the compiler wrote or methods that did not change themselves; --json lists them", "", StringComparison.Ordinal))));
    }

    // The source lists 1.0.0, 2.0.0, a hidden 2.1.0 and a prerelease of 3.0.0.
    [TestMethod]
    [DataRow("2.1.0", "2.1.0", DisplayName = "two versions")]
    [DataRow(null, "2.0.0", DisplayName = "the newest stable one")]
    public async Task PackageVersions_AreFetchedAndCompared(string? newVersion, string expected)
    {
        using var source = PackageApiTests.DemoSource();
        await using var output = new StringWriter();
        string[] versions = [.. new[] { "1.0.0", newVersion }.OfType<string>()];

        var exit = await CliApplication.RunAsync(["diff", "Demo", .. versions, "--source", PackageApiTests.Source, "--json"], output, output, source, context.CancellationToken);

        Assert.AreEqual(0, exit, output.ToString());
        using var doc = JsonDocument.Parse(output.ToString());
        var data = doc.RootElement.GetProperty("data");
        Assert.AreEqual($"1.0.0 -> {expected}", $"{data.GetProperty("before").GetProperty("version")} -> {data.GetProperty("after").GetProperty("version")}");
        Assert.AreSequenceEqual(["lib/net10.0/Demo.dll differs"], ComparedAssemblies(doc));
    }

    // In a repository a folder often has the name of the package that is built in it.
    [TestMethod]
    [DataRow("1.0.0")]
    [DataRow("1.0.0", "2.0.0")]
    public async Task PackageVersions_AreAskedForAlsoWhereAFolderHasThatName(params string[] versions)
    {
        var folder = Directory.CreateDirectory("Folder.Named.Like.A.Package").Name;
        using var source = PackageApiTests.DemoSource();
        await using var output = new StringWriter();

        var exit = await CliApplication.RunAsync(["diff", folder, .. versions, "--source", PackageApiTests.Source, "--json"], output, output, source, context.CancellationToken);

        Assert.AreEqual(2, exit);
        Assert.Contains("\"package-not-found\"", output.ToString());
    }

    [TestMethod]
    public async Task ThreeArguments_AreAPackageAndTwoVersions()
    {
        var result = await Fixtures.RunCliAsync(context, "diff", s_fixture, s_fixture, "1.0.0", "--plain");

        Assert.AreEqual(2, result.Exit);
        Assert.Contains("ref diff Serilog 4.3.0 4.4.2", result.Error);
    }

    [TestMethod]
    public void Render_KeepsTheNamespacesWhereTwoNamesWouldReadTheSame()
    {
        var side = new DiffSide("a.dll", "assembly", "A", "1.0.0", null, null, null, null, "aaa");
        var orderMoved = new DiffAssemblyResult("A", false, [], [], [], [],
            AddedMethods: ["Ns.T.M(New.Order)", "Ns.T.N(System.Int32)"], RemovedMethods: ["Ns.T.M(Old.Order)"]);

        var text = DiffText.Render(new("assembly", side, side, DiffInspector.NormalizedIlStatus, [orderMoved]));

        Assert.Contains("method + Ns.T.M(New.Order)", text);
        Assert.Contains("method - Ns.T.M(Old.Order)", text);
        Assert.Contains("method + Ns.T.N(Int32)", text);
        Assert.Contains("Assembly A: 3 methods", text);
    }

    [TestMethod]
    public async Task Type_LimitsApiMethodsAndEffects()
    {
        var result = await Fixtures.RunCliAsync(context, "diff", OrdersPath("Old"), OrdersPath("New"), "--type", "RefTrace.EffectsSince.Logging", "--json");

        Assert.AreEqual(0, result.Exit, result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        var assembly = doc.RootElement.GetProperty("data").GetProperty("assemblies")[0];
        Assert.DoesNotContain("Orders", $"{assembly.GetProperty("apiChanges")}{assembly.GetProperty("addedMethods")}{assembly.GetProperty("changedMethods")}{assembly.GetProperty("effectChanges")}");
    }

    [TestMethod]
    public async Task Help_KnowsTheAlias()
    {
        var name = await Fixtures.RunCliAsync(context, "help", "diff");
        var alias = await Fixtures.RunCliAsync(context, "help", "dif");

        Assert.AreEqual(0, alias.Exit, alias.Error);
        Assert.AreEqual(name.Output, alias.Output);
    }

    [TestMethod]
    public async Task MismatchedKinds_AreRejectedWithExit2()
    {
        var root = TempDir();
        var dir = Path.Combine(root, "folder");
        var file = Path.Combine(root, "a.md");
        var pkg = Path.Combine(root, "a.nupkg");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(file, "x", context.CancellationToken);
        await File.WriteAllTextAsync(pkg, "not a zip", context.CancellationToken);

        Assert.AreEqual(2, (await Fixtures.RunCliAsync(context, "diff", dir, file, "--json")).Exit);
        Assert.AreEqual(2, (await Fixtures.RunCliAsync(context, "diff", s_fixture, pkg, "--json")).Exit);
        Assert.AreEqual(2, (await Fixtures.RunCliAsync(context, "diff", file, file, "--framework", "net11.0", "--json")).Exit);
    }

    [TestMethod]
    public void CompareAssemblyPair_ReferenceAssembly_SkipsEffectsShapesAndLayers()
    {
        var oldRef = CreateReferenceAssemblyPe(new("88887777-6666-5555-4444-333322221111"), static (_, _, _) => { });
        var newRef = CreateReferenceAssemblyPe(new("11112222-3333-4444-5555-666677778888"), static (metadata, objRef, stubOffset) =>
        {
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, metadata.GetOrAddString("Other"), metadata.GetOrAddString("InternalHelper"),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(2));
            var ptrSig = new BlobBuilder();
            new BlobEncoder(ptrSig).MethodSignature().Parameters(1, r => r.Void(), p => p.AddParameter().Type().Pointer().Int32());
            metadata.AddMethodDefinition(MethodAttributes.Private | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("Stub"), metadata.GetOrAddBlob(ptrSig), stubOffset, MetadataTokens.ParameterHandle(1));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Other"), metadata.GetOrAddString("PublicAdded"),
                objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(3));
        });

        var comparison = DiffInspector.CompareAssemblyPair(
            new(oldRef, "old/ref/Sample.dll"),
            new(newRef, "new/ref/Sample.dll"));

        Assert.IsTrue(comparison.Before.IsReferenceAssembly);
        Assert.IsTrue(comparison.After.IsReferenceAssembly);
        Assert.IsEmpty(comparison.Result.EffectChanges);
        Assert.IsEmpty(comparison.Result.ShapeChanges);
        Assert.IsEmpty(comparison.Result.LayerChanges);
        Assert.ContainsSingle(c => c is { Name: "Other.PublicAdded", Change: "added" }, comparison.Result.ApiChanges);
    }

    private static byte[] CreateReferenceAssemblyPe(Guid mvid, Action<MetadataBuilder, EntityHandle, int> addExtra)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("RefSample.dll"), metadata.GetOrAddGuid(mvid), default, default);
        var asm = metadata.AddAssembly(metadata.GetOrAddString("RefSample"), new Version(1, 0, 0, 0),
            default, default, 0, AssemblyHashAlgorithm.None);
        var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0),
            default, default, 0, default);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var objRef = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));

        var refAttr = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System.Runtime.CompilerServices"), metadata.GetOrAddString("ReferenceAssemblyAttribute"));
        var attrCtorSig = new BlobBuilder();
        new BlobEncoder(attrCtorSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Void(), _ => { });
        var refCtor = metadata.AddMemberReference(refAttr, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(attrCtorSig));
        var attrBlob = new BlobBuilder();
        attrBlob.WriteUInt16(1);
        attrBlob.WriteUInt16(0);
        metadata.AddCustomAttribute(asm, refCtor, metadata.GetOrAddBlob(attrBlob));

        var bodies = new BlobBuilder();
        var encoder = new MethodBodyStreamEncoder(bodies);
        var stubIl = new InstructionEncoder(new BlobBuilder());
        stubIl.OpCode(ILOpCode.Ldnull);
        stubIl.OpCode(ILOpCode.Throw);
        var stubOffset = encoder.AddMethodBody(stubIl);

        var voidSig = new BlobBuilder();
        new BlobEncoder(voidSig).MethodSignature().Parameters(0, r => r.Void(), _ => { });
        var voidSigBlob = metadata.GetOrAddBlob(voidSig);

        metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Sample"), metadata.GetOrAddString("BaseType"),
            objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
            metadata.GetOrAddString("Keep"), voidSigBlob, stubOffset, MetadataTokens.ParameterHandle(1));

        addExtra(metadata, objRef, stubOffset);

        var output = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll), new MetadataRootBuilder(metadata), bodies, flags: CorFlags.ILOnly).Serialize(output);
        return output.ToArray();
    }

    private static void WritePackage(
        string path,
        string id,
        string version,
        string description,
        string? tags,
        IReadOnlyList<(string Framework, string Id, string Version)> dependencies,
        IReadOnlyList<(string EntryPath, byte[] Content)> files)
    {
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        var depXml = new StringBuilder();
        foreach (var group in dependencies.GroupBy(d => d.Framework))
        {
            depXml.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"""      <group targetFramework="{group.Key}">""");
            foreach (var dep in group)
                depXml.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"""        <dependency id="{dep.Id}" version="{dep.Version}" />""");
            depXml.AppendLine("      </group>");
        }
        var tagsXml = tags is null ? "" : $"\n    <tags>{tags}</tags>";
        var nuspec = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
              <metadata>
                <id>{id}</id>
                <version>{version}</version>
                <description>{description}</description>{tagsXml}
                <dependencies>
            {depXml}    </dependencies>
              </metadata>
            </package>
            """;
        var specEntry = zip.CreateEntry($"{id}.nuspec");
        using (var writer = new StreamWriter(specEntry.Open(), Encoding.UTF8))
            writer.Write(nuspec);
        foreach (var (entryPath, content) in files)
        {
            var entry = zip.CreateEntry(entryPath);
            using var entryStream = entry.Open();
            entryStream.Write(content);
        }
    }
}
