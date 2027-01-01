using System.Globalization;
using System.Text.Json;
using RefTrace.Build;
using RefTrace.Cli;
using RefTrace.Core;

namespace RefTrace.Tests;

[TestClass]
public sealed class CliTests(TestContext context)
{
    private string AssetsFile()
    {
        var path = Path.Combine(context.TestTempDirectory!, "project.assets.json");
        File.WriteAllText(path, Fixtures.Assets);
        return path;
    }

    private Task<(int Exit, string Output, string Error)> RunAsync(params string[] args)
        => Fixtures.RunCliAsync(context, args);

    [TestMethod]
    public async Task Assets_Json_HasVersionedSchemaAndGraphEvidence()
    {
        var result = await RunAsync("assets", AssetsFile(), "--json");
        Assert.AreEqual(0, result.Exit);
        Assert.AreEqual("", result.Error);
        using var json = JsonDocument.Parse(result.Output);
        Assert.AreEqual(2, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual("assets", json.RootElement.GetProperty("kind").GetString());
        Assert.AreEqual("net10.0", json.RootElement.GetProperty("data").GetProperty("framework").GetString());
        Assert.AreEqual(4, json.RootElement.GetProperty("data").GetProperty("nodes").GetArrayLength());
    }

    [TestMethod]
    public async Task Packages_Assets_ShowAnalyzerAssetsOrSayTheyWereNotRecorded()
    {
        var unrecorded = await RunAsync("packages", AssetsFile(), "--assets", "--plain");
        Assert.AreEqual(0, unrecorded.Exit);
        Assert.Contains(CliApplication.AnalyzerAssetsNotRecorded, unrecorded.Output);

        var path = Path.Combine(context.TestTempDirectory!, "analyzers.assets.json");
        await File.WriteAllTextAsync(path, Fixtures.WithAnalyzerAssets(), context.CancellationToken);
        var plain = await RunAsync("packages", path, "--assets", "--plain");
        Assert.Contains(string.Join(Environment.NewLine, "  compile: ref/net10.0/Alpha.dll",
            "  analyzer: analyzers/dotnet/roslyn4.8/cs/Alpha.Analyzers.dll"), plain.Output);
        Assert.DoesNotContain(CliApplication.AnalyzerAssetsNotRecorded, plain.Output);
        var json = await RunAsync("packages", path, "--assets", "--json");
        using var document = JsonDocument.Parse(json.Output);
        var data = document.RootElement.GetProperty("data");
        Assert.IsTrue(data.GetProperty("analyzerAssetsRecorded").GetBoolean());
        var alpha = data.GetProperty("packages").EnumerateArray().Single(p => p.GetProperty("id").GetString() == "Alpha");
        Assert.AreEqual(2, alpha.GetProperty("analyzerAssets").GetArrayLength());
    }

    [TestMethod]
    public async Task Why_KnownAndMissingDependencies_HaveDistinctExitCodes()
    {
        var path = AssetsFile();
        var found = await RunAsync("why", "Beta", path, "--plain");
        Assert.AreEqual(0, found.Exit);
        Assert.Contains("App.Core/1.0.0 -> Alpha/2.0.0 -> Beta/3.0.0", found.Output);
        var missing = await RunAsync("why", "Absent", path, "--json");
        Assert.AreEqual(1, missing.Exit);
        using var json = JsonDocument.Parse(missing.Output);
        Assert.IsFalse(json.RootElement.GetProperty("data").GetProperty("trace").GetProperty("found").GetBoolean());
    }

    [TestMethod]
    public async Task Check_ViolationAllowedAndInvalidRules_HaveDistinctExitCodes()
    {
        var path = AssetsFile();
        var violation = await RunAsync("check", path, "--forbid-package", "Beta", "--json");
        Assert.AreEqual(1, violation.Exit);
        using var json = JsonDocument.Parse(violation.Output);
        Assert.AreEqual("Beta", json.RootElement.GetProperty("data").GetProperty("violations")[0].GetProperty("dependency").GetProperty("id").GetString());
        Assert.AreEqual(0, (await RunAsync("check", path, "--forbid-package", "Other.*")).Exit);
        Assert.AreEqual(2, (await RunAsync("check", path)).Exit);
    }

    [TestMethod]
    public async Task MissingFileAndUnknownOption_ProduceJsonErrors()
    {
        var missing = await RunAsync("assets", Path.Combine(context.TestTempDirectory!, "missing.json"), "--json");
        Assert.AreEqual(2, missing.Exit);
        using var json = JsonDocument.Parse(missing.Output);
        Assert.AreEqual("error", json.RootElement.GetProperty("kind").GetString());
        Assert.AreEqual("", missing.Error);
        var invalid = await RunAsync("assets", "unused.json", "--unknown", "--json");
        Assert.AreEqual(2, invalid.Exit);
        Assert.Contains("invalid-argument", invalid.Output);
    }

    [TestMethod]
    [DataRow("packages", "--directly")]
    [DataRow("packages", "--version")]
    [DataRow("packages", "-z")]
    [DataRow("assets", "--nope")]
    [DataRow("warnings", "--gates")]
    [DataRow("outdated", "--prereleases")]
    [DataRow("cleanup", "--nope")]
    [DataRow("suppressions", "--nope")]
    [DataRow("unused", "--nope")]
    [DataRow("api", "--nope")]
    [DataRow("diff", "--nope")]
    [DataRow("sdk", "--nope")]
    [DataRow("review", "--nope")]
    [DataRow("assembly", "--nope")]
    [DataRow("reflection", "--nope")]
    [DataRow("layers", "--nope")]
    [DataRow("effects", "--nope")]
    [DataRow("shapes", "--nope")]
    public async Task UnknownOptionInPositionalSlot_IsRejectedAsInvalidArgument(string command, string flag)
    {
        var result = await RunAsync(command, flag, "--json");
        Assert.AreEqual(2, result.Exit);
        Assert.AreEqual("", result.Error);
        using var json = JsonDocument.Parse(result.Output);
        Assert.AreEqual("error", json.RootElement.GetProperty("kind").GetString());
        var data = json.RootElement.GetProperty("data");
        Assert.AreEqual("invalid-argument", data.GetProperty("code").GetString());
        Assert.Contains(flag, data.GetProperty("message").GetString()!);
    }

    [TestMethod]
    public async Task Why_AndNestedCommands_RejectUnknownOptionsInPositionalSlots()
    {
        var path = AssetsFile();
        foreach (string[] args in (string[][])
        [
            ["why", "--nope", path, "--json"],
            ["why", "Beta", "--nope", "--json"],
            ["check", "--forbid-package", "Beta", "--nope", "--json"],
            ["aot", "inspect", "--nope", "--json"],
            ["aot", "publish", "--nope", "--rid", "osx-arm64", "--output", Path.Combine(context.TestTempDirectory!, "unused"), "--json"],
            ["versions", "--nope", "--current", "1.0.0", "--json"],
            ["cleanup", "existing.cs", "--nope", "--json"]
        ])
        {
            var result = await RunAsync(args);
            Assert.AreEqual(2, result.Exit, string.Join(' ', args));
            Assert.AreEqual("", result.Error, string.Join(' ', args));
            using var json = JsonDocument.Parse(result.Output);
            Assert.AreEqual("error", json.RootElement.GetProperty("kind").GetString(), string.Join(' ', args));
            Assert.AreEqual("invalid-argument", json.RootElement.GetProperty("data").GetProperty("code").GetString(), string.Join(' ', args));
            Assert.Contains("--nope", json.RootElement.GetProperty("data").GetProperty("message").GetString()!, string.Join(' ', args));
        }
    }

    [TestMethod]
    public async Task Api_WithTheVersionAsAnOption_NamesThePositionalForm()
    {
        // --version is ref's own option; the generic message named only the stray version (2026-12-12).
        var result = await RunAsync("api", "Meziantou.Framework", "--version", "5.0.15", "--json");
        Assert.AreEqual(2, result.Exit, result.Output);
        using var json = JsonDocument.Parse(result.Output);
        Assert.AreEqual("The version is the second argument, not an option: ref api Meziantou.Framework 5.0.15. "
                        + "--version prints ref's own version.",
            json.RootElement.GetProperty("data").GetProperty("message").GetString());
    }

    [TestMethod]
    public async Task UnknownOption_AfterAValueOfAnOptionWithSeveralValues_IsRejected()
    {
        // --files takes several values per name; a mistyped --gate after its first file was taken as a second file.
        var result = await RunAsync("warnings", "--files", AssetsFile(), "--gates", "--json");
        Assert.AreEqual(2, result.Exit, result.Output);
        using var json = JsonDocument.Parse(result.Output);
        var data = json.RootElement.GetProperty("data");
        Assert.AreEqual("invalid-argument", data.GetProperty("code").GetString());
        Assert.AreEqual("Unrecognized option '--gates'. Repeat --files before a value that starts with '-'.",
            data.GetProperty("message").GetString());

        var positional = await RunAsync("packages", "--nope", "--plain");
        Assert.AreEqual(2, positional.Exit);
        Assert.Contains("A path or name that starts with '-' goes after '--'.", positional.Error);
    }

    [TestMethod]
    public async Task OptionValuesAndPathsAfterDoubleDash_StillAllowLeadingHyphens()
    {
        var path = AssetsFile();

        // Option values starting with `-` / `--` remain valid.
        var optionValue = await RunAsync("packages", path, "--package", "--literal", "--json");
        Assert.AreEqual(0, optionValue.Exit, optionValue.Output + optionValue.Error);
        using var packagesJson = JsonDocument.Parse(optionValue.Output);
        Assert.AreEqual("packages", packagesJson.RootElement.GetProperty("kind").GetString());

        // A positional token starting with `--` after `--` reaches the command instead of failing option validation.
        var whyLiteral = await RunAsync("why", "--json", "--", "--literal", path);
        Assert.AreEqual(1, whyLiteral.Exit, whyLiteral.Output + whyLiteral.Error);
        using var whyJson = JsonDocument.Parse(whyLiteral.Output);
        Assert.AreEqual("why", whyJson.RootElement.GetProperty("kind").GetString());
        Assert.AreEqual("--literal", whyJson.RootElement.GetProperty("data").GetProperty("trace").GetProperty("dependency").GetString());

        // The same `--literal` text as an option value before `--` and as a positional path after `--` must not collide.
        var sameTokenBothSides = await RunAsync("packages", "--package", "--literal", "--json", "--", "--literal");
        Assert.AreEqual(2, sameTokenBothSides.Exit);
        using var missingJson = JsonDocument.Parse(sameTokenBothSides.Output);
        Assert.AreEqual("file-not-found", missingJson.RootElement.GetProperty("data").GetProperty("code").GetString());

        var helpWithUnknown = await RunAsync("packages", "--nope", "--help");
        Assert.AreEqual(0, helpWithUnknown.Exit);
    }

    [TestMethod]
    public async Task Assembly_Json_ContainsStaticMetadata()
    {
        var result = await RunAsync("assembly", typeof(CliApplication).Assembly.Location, "--type", "RefTrace.Cli.CliApplication", "--json");
        Assert.AreEqual(0, result.Exit);
        using var json = JsonDocument.Parse(result.Output);
        var data = json.RootElement.GetProperty("data");
        Assert.AreEqual("RefTrace.Cli", data.GetProperty("identity").GetProperty("name").GetString());
        Assert.AreEqual("RefTrace.Cli.CliApplication", data.GetProperty("types")[0].GetProperty("name").GetString());
    }

    [TestMethod]
    [DataRow("assembly")]
    [DataRow("reflection")]
    [DataRow("layers")]
    [DataRow("effects")]
    [DataRow("shapes")]
    [DataRow("aot", "inspect")]
    public async Task DirectoryInsteadOfADll_IsCalledOne(params string[] command)
    {
        var result = await RunAsync([.. command, AppContext.BaseDirectory, "--json"]);

        Assert.AreEqual(2, result.Exit);
        Assert.Contains("This is a directory. Name the DLL in it.", result.Output);
    }

    [TestMethod]
    public async Task Help_ListsSupportedCommands()
    {
        var result = await RunAsync("--help");
        Assert.AreEqual(0, result.Exit);
        Assert.Contains("assets [<project>]", result.Output);
        Assert.Contains("review [<input>]", result.Output);
        Assert.Contains("assembly <file>", result.Output);
        var commandHelp = await RunAsync("assembly", "--help");
        Assert.AreEqual(0, commandHelp.Exit);
        Assert.Contains("--type", commandHelp.Output);
        Assert.DoesNotContain("--json <value>", commandHelp.Output);
        Assert.DoesNotContain("--plain <value>", commandHelp.Output);
    }

    [TestMethod]
    public async Task Help_HasAQuestionForEveryCommandAndFitsTheScreen()
    {
        var overview = (await RunAsync("help")).Output.ReplaceLineEndings("\n").Split('\n');

        var commands = overview.Where(line => line.StartsWith("  ", StringComparison.Ordinal)).Select(line => line.Trim().Split(' ')[0]);
        Assert.AreSequenceEqual(CliHelp.Questions.Select(question => question.Command), commands);
        Assert.IsLessThanOrEqualTo(90, overview.Max(line => line.Length));
    }

    // It reads a saved NuGet index for scripts, so the overview leaves it out.
    [TestMethod]
    public async Task Help_OfACommandThatTheOverviewLeavesOut_IsStillThere()
    {
        var overview = await RunAsync("help");
        var details = await RunAsync("help", "versions");

        Assert.DoesNotContain("  versions ", overview.Output);
        Assert.Contains("ref versions <index> [options]", details.Output);
    }

    [TestMethod]
    [DataRow("help")]
    [DataRow("--help")]
    [DataRow("-h")]
    public async Task Help_RootForms_ShowTheSameConciseOverview(string argument)
    {
        var result = await RunAsync(argument);
        Assert.AreEqual(0, result.Exit);
        Assert.AreEqual("", result.Error);
        Assert.AreEqual((await RunAsync()).Output, result.Output);
        Assert.Contains("Usage: ref <command>", result.Output);
        Assert.Contains("Details: ref help <command>", result.Output);
        Assert.DoesNotContain("RefTrace.Cli", result.Output);
        Assert.IsLessThanOrEqualTo(32, result.Output.Split('\n').Length);
    }

    [TestMethod]
    public async Task Help_NestedCommand_MatchesOptionAndShowsRequiredArguments()
    {
        var result = await RunAsync("help", "aot", "publish");
        Assert.AreEqual(0, result.Exit);
        Assert.AreEqual("", result.Error);
        Assert.AreEqual((await RunAsync("aot", "publish", "--help")).Output, result.Output);
        Assert.Contains("ref aot publish <project>", result.Output);
        Assert.Contains("--rid", result.Output);
        Assert.Contains("--output", result.Output);
    }

    [TestMethod]
    public async Task Help_UnknownCommand_FailsWithoutRunningAnInspection()
    {
        var result = await RunAsync("help", "unknown");
        Assert.AreEqual(2, result.Exit);
        Assert.AreEqual("", result.Output);
        Assert.Contains("Unknown command 'unknown'", result.Error);
    }

    [TestMethod]
    [DataRow("--help")]
    [DataRow("help")]
    public async Task Help_ClearsConflictingOutputOptions(string command)
    {
        var result = await RunAsync(command, "--json", "--plain");
        Assert.AreEqual(0, result.Exit);
        Assert.AreEqual("", result.Error);
        Assert.Contains("Usage: ref <command>", result.Output);
        Assert.DoesNotContain("invalid-input", result.Output);
    }

    [TestMethod]
    public async Task Version_UsesTheLibraryArgumentValidation()
    {
        Assert.AreEqual(0, (await RunAsync("--version")).Exit);
        var result = await RunAsync("--version", "--plain");
        Assert.AreEqual(2, result.Exit);
        Assert.Contains("cannot be combined", result.Error);
    }

    [TestMethod]
    public async Task Version_CommandPrintsWhatTheOptionPrints()
    {
        var option = await RunAsync("--version");
        var command = await RunAsync("version");
        Assert.AreEqual(0, command.Exit);
        Assert.AreEqual("", command.Error);
        Assert.AreEqual(option.Output, command.Output);
        Assert.AreNotEqual("", command.Output.Trim());
        var extra = await RunAsync("version", "unexpected");
        Assert.AreEqual(2, extra.Exit);
        Assert.Contains("unexpected", extra.Error);
        Assert.Contains("version", (await RunAsync("help")).Output);
    }

    [TestMethod]
    [DataRow("update")]
    [DataRow("--update")]
    public async Task Update_HelpDescribesTheInstalledToolAndItsSource(string command)
    {
        var help = await RunAsync(command, "--help");
        Assert.AreEqual(0, help.Exit);
        Assert.AreEqual((await RunAsync("help", "update")).Output, help.Output);
        Assert.Contains("--source", help.Output);
        Assert.Contains("--update", (await RunAsync("help")).Output);
    }

    [TestMethod]
    [DataRow("update")]
    [DataRow("--update")]
    public async Task Update_FromBuildOutputLeavesInstalledToolsAlone(string command)
    {
        var result = await RunAsync(command, "--json");
        Assert.AreEqual(2, result.Exit);
        using var json = JsonDocument.Parse(result.Output);
        Assert.AreEqual("unsupported-installation", json.RootElement.GetProperty("data").GetProperty("code").GetString());
        var unexpected = await RunAsync(command, "unexpected", "--json");
        Assert.AreEqual(2, unexpected.Exit);
        using var invalid = JsonDocument.Parse(unexpected.Output);
        Assert.AreEqual("invalid-argument", invalid.RootElement.GetProperty("data").GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task Suggestions_Prefix_ReturnsMatchingCommands()
    {
        var result = await RunAsync("[suggest]", "ass");
        Assert.AreEqual(0, result.Exit);
        Assert.AreEqual("", result.Error);
        string[] expected = ["assembly", "assets"];
        CollectionAssert.AreEquivalent(expected,
            result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    [TestMethod]
    public async Task Check_RepeatedPatterns_AreAllApplied()
    {
        var result = await RunAsync("check", AssetsFile(), "--forbid-package", "Nothing", "--forbid-package", "Beta", "--plain");
        Assert.AreEqual(1, result.Exit);
        Assert.Contains("matches 'Beta'", result.Output);
    }

    [TestMethod]
    public async Task Packages_ReportsOnlyResolvedPackagesAndTheirOrigin()
    {
        var result = await RunAsync("packages", AssetsFile(), "--json");
        Assert.AreEqual(0, result.Exit);
        Assert.IsFalse(result.Output.Contains('\u001b'));
        using var json = JsonDocument.Parse(result.Output);
        var packages = json.RootElement.GetProperty("data").GetProperty("packages");
        Assert.AreEqual(2, packages.GetArrayLength());
        Assert.AreEqual("Alpha", packages[0].GetProperty("id").GetString());
        Assert.AreEqual("2.0.0", packages[0].GetProperty("version").GetString());
        Assert.IsFalse(packages[0].GetProperty("direct").GetBoolean());
        Assert.IsFalse(packages.EnumerateArray().Any(p => p.GetProperty("id").GetString() == "App.Core"));
    }

    [TestMethod]
    public async Task Terminal_EscapesArtifactTextAndKeepsPlainAndJsonModesSeparate()
    {
        var path = Path.Combine(context.TestTempDirectory!, "[red]project.assets.json");
        await File.WriteAllTextAsync(path, Fixtures.Assets, context.CancellationToken);
        var rich = await RunAsync("packages", path);
        Assert.AreEqual(0, rich.Exit);
        Assert.Contains("REFTRACE", rich.Output);
        Assert.Contains("Resolved version", rich.Output);
        Assert.Contains("[red]project.assets.json", rich.Output);
        var plain = await RunAsync("packages", path, "--plain");
        Assert.AreEqual(0, plain.Exit);
        Assert.IsFalse(plain.Output.Contains("REFTRACE", StringComparison.Ordinal));
        var incompatible = await RunAsync("packages", path, "--json", "--plain");
        Assert.AreEqual(2, incompatible.Exit);
        using var json = JsonDocument.Parse(incompatible.Output);
        Assert.AreEqual("error", json.RootElement.GetProperty("kind").GetString());
    }

    // grep and agents read a pipe line by line: a name that is broken there is not found.
    [TestMethod]
    [DataRow("packages")]
    [DataRow("assets")]
    [DataRow("check", "--forbid-package", "Long.*")]
    public async Task OutputThatIsNoTerminal_IsNotBrokenAtAWidth(params string[] command)
    {
        var name = "Long." + new string('x', 150);
        var path = Path.Combine(context.TestTempDirectory!, "project.assets.json");
        await File.WriteAllTextAsync(path, Fixtures.Assets.Replace("Beta", name, StringComparison.Ordinal), context.CancellationToken);

        var result = await RunAsync([command[0], path, .. command[1..]]);

        var lines = result.Output.ReplaceLineEndings("\n").Split('\n');
        Assert.ContainsSingle(line => line.Contains(name, StringComparison.Ordinal) && line.Contains("3.0.0", StringComparison.Ordinal), lines);
        Assert.Contains(path, lines);
        Assert.AreEqual("REFTRACE · " + command[0].ToUpperInvariant(), lines[0]);
    }

    [TestMethod]
    [DataRow("declared method RefTrace.Tests.ReflectionSamples.IteratorWithFinally", "System.Type.GetType", "reflection")]
    [DataRow(" IL_", "cli-enable-banked-quota-resets", "shapes", "--gate-call", "RefTrace.ShapeFixtures.GateFlags.IsEnabled")]
    public async Task OutputThatIsNoTerminal_HasATablesRowOnOneLine(string caller, string target, params string[] command)
    {
        var result = await RunAsync([command[0], typeof(ReflectionSamples).Assembly.Location, .. command[1..]]);

        Assert.ContainsSingle(line => line.Contains(caller, StringComparison.Ordinal) && line.Contains(target, StringComparison.Ordinal), result.Output.Split('\n'));
    }

    [TestMethod]
    public async Task Runtime_InvalidPidAndDuration_ProduceJsonErrors()
    {
        Assert.AreEqual(2, (await RunAsync("runtime", "--pid", "0", "--json")).Exit);
        var result = await RunAsync("runtime", "--pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), "--seconds", "0", "--json");
        Assert.AreEqual(2, result.Exit);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Contains("--seconds", json.RootElement.GetProperty("data").GetProperty("message").GetString()!);
    }

    // dotnet ignores a global.json that it can't read.
    [TestMethod]
    [DataRow("""{"sdk":{"version":"11.0.100","rollForward":"latestMajor"}}""", "asks for 11.0.100, rollForward latestMajor.")]
    [DataRow("""{"sdk":{"version":"11.0.100","rollForward":"latestMajor"}}""", "asks for 11.0.100, rollForward latestMajor.", "--plain")]
    [DataRow("""{"sdk":{"version":"11.0.100"} /* text */}""", "asks for 11.0.100.")]
    [DataRow("""{"test":{"runner":"Microsoft.Testing.Platform"}}""", "names no SDK version, or is no valid JSON, so dotnet takes the newest installed SDK.")]
    [DataRow("""{"sdk":{"version":"11.0.100",}}""", "names no SDK version, or is no valid JSON, so dotnet takes the newest installed SDK.")]
    public async Task Sdk_SaysWhatTheGlobalJsonAboveTheFolderAsksFor(string globalJson, string reason, params string[] options)
    {
        var path = Path.Combine(context.TestTempDirectory!, "global.json");
        await File.WriteAllTextAsync(path, globalJson, context.CancellationToken);
        var folder = Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "src")).FullName;

        var result = await RunAsync(["sdk", folder, .. options]);

        Assert.Contains($"{path} {reason}", result.Output.ReplaceLineEndings("\n").Split('\n'));
    }

    [TestMethod]
    public async Task Sdk_OfAFolderWithoutAGlobalJson_SaysSoAndNothingElse()
    {
        var result = await RunAsync("sdk", Path.GetPathRoot(AppContext.BaseDirectory)!, "--json");

        using var json = JsonDocument.Parse(result.Output);
        Assert.AreSequenceEqual(["No global.json here or above: dotnet takes the newest installed SDK."],
            json.RootElement.GetProperty("data").GetProperty("notes").EnumerateArray().Select(note => note.GetString()));
    }

    [TestMethod]
    public async Task Sdk_ThatWasNamedItself_NeedsNoReason()
    {
        var folder = Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "11.0.100-named")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "Sdks"));
        await File.WriteAllTextAsync(Path.Combine(folder, "dotnet.dll"), "fixture", context.CancellationToken);

        var result = await RunAsync("sdk", folder, "--json");

        using var json = JsonDocument.Parse(result.Output);
        Assert.AreEqual(0, json.RootElement.GetProperty("data").GetProperty("notes").GetArrayLength());
    }

    [TestMethod]
    [DataRow("dotnet", "Shop", "dotnet Shop")]
    [DataRow("Shop", "Shop", "Shop")]
    [DataRow("dotnet", null, "dotnet")]
    public void Processes_TellOneDotnetFromTheNext(string name, string? entryAssembly, string shown)
    {
        using var writer = new StringWriter();

        TerminalRenderer.Render("processes", new ProcessReport([new(4711, name, entryAssembly)]), writer);

        Assert.Contains($"│ 4711 │ {shown,-7} │", writer.ToString().ReplaceLineEndings("\n").Split('\n'));
    }

    [TestMethod]
    public async Task Runtime_AcceptsModulesOfOlderSkills_AndDoesNotOfferIt()
    {
        var help = await RunAsync("help", "runtime");
        var result = await RunAsync("runtime", "--pid", "2147483647", "--modules", "--plain");

        Assert.DoesNotContain("--modules", help.Output);
        Assert.StartsWith("error [diagnostics-unavailable]", result.Error);
    }

    [TestMethod]
    [DataRow("29.5", "29")]
    [DataRow("29,5", "29")]
    [DataRow("1", "0.5")]
    [DataRow("1", "0,5")]
    [DataRow("0.25", "0,25")]
    [DataRow("0,25", "0.25")]
    public async Task Runtime_AustrianDecimalDurationsApplyTheTimeoutComparison(string seconds, string timeout)
    {
        await AssertAustrianDurationErrorAsync("--timeout must exceed --seconds",
            "runtime", "--pid", "2147483647", "--seconds", seconds, "--timeout", timeout, "--json");
    }

    [TestMethod]
    [DataRow("1799.5")]
    [DataRow("1799,5")]
    public async Task AotPublish_AustrianDecimalTimeoutBelowLimitReachesOutputValidation(string timeout)
    {
        var project = Path.Combine(context.TestTempDirectory!, "Fixture.csproj");
        await File.WriteAllTextAsync(project, "<Project/>", context.CancellationToken);
        await AssertAustrianDurationErrorAsync("Use a separate output directory",
            "aot", "publish", project, "--rid", "osx-arm64", "--output", Path.GetDirectoryName(project)!,
            "--timeout", timeout, "--json");
    }

    [TestMethod]
    [DataRow("--seconds", "1.2,3")]
    [DataRow("--timeout", "1,2,3")]
    [DataRow("--timeout", "1e99")]
    public async Task Runtime_AustrianInvalidDurationNamesTheOptionInJson(string option, string value)
    {
        await AssertAustrianDurationErrorAsync(option, "runtime", "--pid", "0", option, value, "--json");
    }

    private async Task AssertAustrianDurationErrorAsync(string messageFragment, params string[] args)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-AT");
            var result = await RunAsync(args);
            Assert.AreEqual(2, result.Exit);
            Assert.AreEqual("", result.Error);
            using var json = JsonDocument.Parse(result.Output);
            Assert.AreEqual("error", json.RootElement.GetProperty("kind").GetString());
            var data = json.RootElement.GetProperty("data");
            Assert.AreEqual("invalid-argument", data.GetProperty("code").GetString());
            Assert.Contains(messageFragment, data.GetProperty("message").GetString()!);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [TestMethod]
    public async Task Reflection_FindingsAreAnExplicitPolicyNotAnImplicitFailure()
    {
        var file = typeof(ReflectionSamples).Assembly.Location;
        var report = await RunAsync("reflection", file, "--json");
        Assert.AreEqual(0, report.Exit);
        using var json = JsonDocument.Parse(report.Output);
        Assert.AreEqual("reflection", json.RootElement.GetProperty("kind").GetString());
        Assert.IsGreaterThan(0, json.RootElement.GetProperty("data").GetProperty("findings").GetArrayLength());
        Assert.AreEqual(1, (await RunAsync("reflection", file, "--fail-on-findings", "--json")).Exit);
    }

    [TestMethod]
    public async Task AotInspect_CompatibilityDeclarationRemainsUnproven()
    {
        var file = Path.Combine(context.TestTempDirectory!, "claimed-compatible.dll");
        await using (var stream = SafetyPe.Create([0x2a], true)) await File.WriteAllBytesAsync(file, stream.ToArray(), context.CancellationToken);
        var result = await RunAsync("aot", "inspect", file, "--json");
        Assert.AreEqual(0, result.Exit);
        using var json = JsonDocument.Parse(result.Output);
        var data = json.RootElement.GetProperty("data");
        Assert.AreEqual("not-established", data.GetProperty("assessment").GetString());
        Assert.IsTrue(data.GetProperty("declaredAotCompatible").GetBoolean());
    }

    [TestMethod]
    public async Task AotPublish_InvalidProjectDoesNotCreateBuildOutput()
    {
        var output = Path.Combine(context.TestTempDirectory!, "must-not-exist");
        var result = await RunAsync("aot", "publish", "missing.csproj", "--rid", "osx-arm64", "--output", output, "--json");
        Assert.AreEqual(2, result.Exit);
        Assert.IsFalse(Directory.Exists(output));
    }

    [TestMethod]
    public async Task Assembly_Json_PreservesMetadataAndDebugEvidence()
    {
        var file = Path.Combine(context.TestTempDirectory!, "metadata.dll");
        await using (var image = SafetyPe.Create([0x2a], declaredAot: true, debug: true))
            await File.WriteAllBytesAsync(file, image.ToArray(), context.CancellationToken);
        var result = await RunAsync("assembly", file, "--json");
        Assert.AreEqual(0, result.Exit);
        using var json = JsonDocument.Parse(result.Output);
        var data = json.RootElement.GetProperty("data");
        Assert.AreEqual("True", data.GetProperty("assemblyMetadata").GetProperty("IsAotCompatible").GetString());
        Assert.IsTrue(data.GetProperty("debugDirectoryKinds").EnumerateArray().Any(x => x.GetString() == "CodeView"));
    }

    [TestMethod]
    public async Task Api_VersionHint_HandlesLeadingFlagsAndEquals_AndUnknownHelpRespectsJson()
    {
        var leading = await RunAsync("--json", "api", "Demo", "--version", "1.0.0");
        Assert.AreEqual(2, leading.Exit);
        using (var doc = JsonDocument.Parse(leading.Output))
            Assert.Contains("ref api Demo 1.0.0", doc.RootElement.GetProperty("data").GetProperty("message").GetString()!);

        var equals = await RunAsync("api", "Demo", "--version=2.0.0", "--json");
        Assert.AreEqual(2, equals.Exit);
        using (var doc = JsonDocument.Parse(equals.Output))
            Assert.Contains("ref api Demo 2.0.0", doc.RootElement.GetProperty("data").GetProperty("message").GetString()!);

        var unknownHelp = await RunAsync("help", "nonexistent", "--json");
        Assert.AreEqual(2, unknownHelp.Exit);
        using (var doc = JsonDocument.Parse(unknownHelp.Output))
        {
            Assert.AreEqual("error", doc.RootElement.GetProperty("kind").GetString());
            Assert.Contains("Unknown command 'nonexistent'", doc.RootElement.GetProperty("data").GetProperty("message").GetString()!);
        }
    }

    [TestMethod]
    public void Rendering_ShowsUnmeasuredWithProblem_ReviewErrors_AndAotPublishTruncation()
    {
        var report = new SuppressionsReport("Demo.slnx", "/repo", "fail", Gate: true, Measured: false, Online: false,
            "11.0.100", null, null, null, [],
            [new SuppressionRow(SuppressionsInspector.Unannotated, SourceSuppressions.Pragma, "A.cs", 3, "CS0168", "#pragma warning disable CS0168", Fails: true)
            {
                Problem = "missing trigger",
                Unmeasured = "file not compiled"
            }])
        {
            Counts = new Dictionary<string, int> { [SuppressionsInspector.Unannotated] = 1 },
            Seconds = new(0.1, 0.1, 0, 0)
        };
        var rendered = SuppressionsText.Render(report);
        Assert.Contains("missing trigger; not measured: file not compiled", rendered);

        var review = new ReviewReport("/repo", "/repo/report.json", 1, 0, 1,
            [new ReviewPackage("Broken", "1.0.0", null, true, false, "failed", "/repo/Broken/1.0.0", "HTTP 503 from feed")],
            new PublishAgeSetting(PackageFeed.NuGetOrg, null, 0, [], []), 0);
        using var reviewWriter = new StringWriter();
        TerminalRenderer.Render("review", review, reviewWriter);
        Assert.Contains("HTTP 503 from feed", reviewWriter.ToString());

        var diagnostics = Enumerable.Range(1, 45).Select(i => new PublishDiagnostic("warning", "IL2026", $"msg {i}")).ToArray();
        var aotPublish = new AotPublishReport("App.csproj", "osx-arm64", "Release", "/repo", "dotnet", [], "/out", "/out/a.log",
            1, "failed", diagnostics, [], "11.0.100", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new("eval", true, new Dictionary<string, string>(), null), null, "inherited");
        using var publishWriter = new StringWriter();
        TerminalRenderer.Render("aot-publish", aotPublish, publishWriter);
        Assert.Contains("Showing the first 40 of 45 diagnostics", publishWriter.ToString());
    }
}
