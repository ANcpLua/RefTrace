using System.Text.Json;
using System.Text.Json.Nodes;
using RefTrace.Build;
using RefTrace.Core;

namespace RefTrace.Tests;

// The behaviour of the standalone `why` command that `ref warnings` keeps (docs/prd/agent-diagnostics.md,
// "Parity: warnings"). The inputs are the ones its tests used, and files recorded from the real engines.
[TestClass]
public sealed class WarningsParityTests(TestContext context)
{
    private static readonly string Root = Path.GetFullPath("/repo");

    internal static string Sarif(params (string Rule, string Level, string Path, int Line, string Message)[] results)
        => new JsonObject
        {
            ["runs"] = new JsonArray(new JsonObject
            {
                ["originalUriBaseIds"] = new JsonObject { ["solutionDir"] = new JsonObject { ["uri"] = new Uri(Root + "/").AbsoluteUri } },
                ["tool"] = new JsonObject
                {
                    ["driver"] = new JsonObject
                    {
                        ["fullName"] = "JetBrains Inspect Code 2026.3.2",
                        ["rules"] = new JsonArray(new JsonObject
                        {
                            ["id"] = "InconsistentNaming",
                            ["helpUri"] = "https://www.jetbrains.com/help/resharper/InconsistentNaming.html",
                            ["relationships"] = new JsonArray(
                                new JsonObject { ["target"] = new JsonObject { ["id"] = "CSHARP.ConstraintViolation" } },
                                new JsonObject { ["target"] = new JsonObject { ["id"] = "XAML.ConstraintViolation" } })
                        })
                    }
                },
                ["results"] = new JsonArray(results.Select(result => (JsonNode)new JsonObject
                {
                    ["ruleId"] = result.Rule,
                    ["level"] = result.Level,
                    ["message"] = new JsonObject { ["text"] = result.Message },
                    ["locations"] = new JsonArray(new JsonObject
                    {
                        ["physicalLocation"] = new JsonObject
                        {
                            ["artifactLocation"] = new JsonObject { ["uri"] = result.Path, ["uriBaseId"] = "solutionDir" },
                            ["region"] = new JsonObject { ["startLine"] = result.Line }
                        }
                    })
                }).ToArray())
            })
        }.ToJsonString();

    private static IReadOnlyList<EngineFinding> Rider(params (string Rule, string Level, string Path, int Line, string Message)[] results)
        => InspectCodeSarif.Parse(Sarif(results), Root).Findings;

    // One warning or error as RefTrace's logger writes it for a build; /repo stands for the solution's folder.
    internal static string Raised(string level, string code, string file, int line, string message, string project = "/repo/App/App.csproj")
        => new JsonObject
        {
            ["level"] = level, ["code"] = code, ["file"] = InRepo(file), ["line"] = line, ["message"] = message, ["project"] = InRepo(project)
        }.ToJsonString();

    private static string InRepo(string path) => path.StartsWith("/repo", StringComparison.Ordinal) ? Root + path["/repo".Length..] : path;

    private static IReadOnlyList<EngineFinding> Build(params string[] raised) => BuildEvents.Parse(string.Join('\n', raised), Root);

    // A file recorded from a real engine, in which the solution's folder is /repo.
    internal static string Recorded(string name, string root)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Recorded", "warnings", name));
        return text.Replace("file:///repo/", new Uri(root + "/").AbsoluteUri).Replace("\"/repo/", "\"" + JsonEncodedText.Encode(root) + "/");
    }

    [TestMethod]
    public void BuildEvents_ReadALocatedWarningWithItsHelpLink()
    {
        var finding = Build(Raised("warning", "CA1050", "/repo/App/Program.cs", 10,
            "Declare types in namespaces (https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/ca1050)")).Single();
        Assert.AreEqual("CA1050", finding.Code);
        Assert.AreEqual("App/Program.cs", finding.Path);
        Assert.AreEqual(10, finding.Line);
        Assert.AreEqual("Declare types in namespaces", finding.Message);
        Assert.EndsWith("/ca1050", finding.Help);
        Assert.AreEqual("App/App.csproj", finding.Project);
        // MSBuild names a relative path as the project's task saw it, from the project's folder.
        Assert.AreEqual("App/Sub/B.cs", Build(Raised("warning", "CS0168", "Sub/B.cs", 3, "unused")).Single().Path);
    }

    [TestMethod]
    public void BuildEvents_ReadProjectLevelAndToolLevelDiagnostics()
    {
        var findings = Build(
            Raised("warning", "NU1603", "/repo/App/App.csproj", 0, "App depends on X (>= 1.0) but X 1.0 was not found."),
            Raised("error", "CS2001", "CSC", 0, "Source file 'Missing.cs' could not be found."),
            Raised("error", "MSB4181", "", 0, "The task returned false but did not log an error."));
        Assert.HasCount(3, findings);
        Assert.AreEqual(("NU1603", "App/App.csproj", 0), (findings[0].Code, findings[0].Path, findings[0].Line));
        Assert.AreEqual(("CS2001", "", "error"), (findings[1].Code, findings[1].Path, findings[1].Level));
        Assert.AreEqual(("MSB4181", "", "error"), (findings[2].Code, findings[2].Path, findings[2].Level));
    }

    [TestMethod]
    public void BuildEvents_KeepOneCopyPerTargetFramework()
    {
        // MSBuild raises the diagnostic once in the build of each target framework, with the same project file.
        var raised = Raised("warning", "CS0168", "/repo/A.cs", 1, "The variable 'x' is declared but never used", "/repo/A.csproj");
        Assert.HasCount(1, Build(raised, raised));
    }

    [TestMethod]
    public void BuildEvents_AreOneJsonObjectPerLine()
    {
        Assert.IsEmpty(Build());
        Assert.IsEmpty(BuildEvents.Parse("\n\r\n", Root));
        Assert.AreEqual("invalid-artifact", Assert.ThrowsExactly<InspectionException>(() => BuildEvents.Parse("Restore complete (0.4s)", Root)).Code);
    }

    [TestMethod]
    public void BuildEvents_AMessageOfSeveralLinesIsOneFinding()
    {
        // NuGet's message for a package downgrade has a line per path. MSBuild's console prints each line as a
        // diagnostic of its own, which reads like three findings; the event has it in one piece.
        var finding = Build(Raised("warning", "NU1605", "/repo/App/App.csproj", 0,
            "Detected package downgrade: X from 2.0.0 to 1.0.0. Reference the package directly from the project to select a different version. \r\n App -> Lib -> X (>= 2.0.0) \r\n App -> X (>= 1.0.0)")).Single();
        Assert.AreEqual(("NU1605", "App/App.csproj"), (finding.Code, finding.Path));
        Assert.AreEqual(3, finding.Message.Split('\n').Length);
        Assert.DoesNotContain("\r", finding.Message);
        // Two downgrades in one project are two events with the same code at the same place, and stay two.
        Assert.HasCount(2, Build(
            Raised("warning", "NU1605", "/repo/App/App.csproj", 0, "Detected package downgrade: X from 2.0.0 to 1.0.0.\n App -> X (>= 1.0.0)"),
            Raised("warning", "NU1605", "/repo/App/App.csproj", 0, "Detected package downgrade: Y from 2.0.0 to 1.0.0.\n App -> Y (>= 1.0.0)")));
    }

    [TestMethod]
    public void BuildEvents_WhatAnSdkFileRaisesForAProjectIsListedAtTheProject()
    {
        // The file of the SDK lies at another path on every machine, and the property that causes the finding
        // is set in the project.
        const string targets = "/usr/local/share/dotnet/sdk/11.0.101/Sdks/Microsoft.NET.Sdk/targets/Microsoft.NET.Sdk.FrameworkReferenceResolution.targets";
        var finding = Build(Raised("warning", "NETSDK1212", targets, 121, "IsTrimmable and EnableTrimAnalyzer are not supported for the target framework.", "/repo/Lib/Lib.csproj")).Single();
        Assert.AreEqual(("Lib/Lib.csproj", 0, "Microsoft.NET.Sdk.FrameworkReferenceResolution.targets:121"), (finding.Path, finding.Line, finding.RaisedIn));
        var row = DiagnosticRows.Join([finding], []).Single();
        Assert.AreEqual((".NET SDK", "build only"), (row.Origin, row.Where));
        Assert.AreEqual("MSBuild raised it in Microsoft.NET.Sdk.FrameworkReferenceResolution.targets:121, a file outside the solution's folder such as an SDK's or a package's, for the project it is listed at", row.Note);

        // A .targets file of the solution raises its finding where it can be fixed. So does one in a folder above
        // the solution's, which MSBuild finds by its name and which belongs to the repository: it is named from
        // the solution's folder, the same on every machine. And so does a source file outside that folder.
        var own = Build(Raised("warning", "MSB4011", "/repo/Directory.Build.targets", 7, "imported twice", "/repo/Lib/Lib.csproj")).Single();
        Assert.AreEqual(("Directory.Build.targets", 7, ""), (own.Path, own.Line, own.RaisedIn));
        var above = Build(Raised("warning", "MSB4011", "/repo/../Directory.Build.targets", 3, "imported twice", "/repo/Lib/Lib.csproj")).Single();
        Assert.AreEqual(("../Directory.Build.targets", 3, ""), (above.Path, above.Line, above.RaisedIn));
        // A file beside the solution's folder is at a place of its own on every machine, like an SDK's.
        var beside = Build(Raised("warning", "MSB4011", "/repo/../build/Common.targets", 3, "imported twice", "/repo/Lib/Lib.csproj")).Single();
        Assert.AreEqual(("Lib/Lib.csproj", 0, "Common.targets:3"), (beside.Path, beside.Line, beside.RaisedIn));
        var linked = Build(Raised("warning", "CS0168", "/repo/../shared/Linked.cs", 4, "unused", "/repo/Lib/Lib.csproj")).Single();
        Assert.AreEqual((4, ""), (linked.Line, linked.RaisedIn));
        Assert.EndsWith("Linked.cs", linked.Path);
    }

    [TestMethod]
    public void BuildEvents_AWarningWithoutAnIdIsAFinding()
    {
        // A tool that an Exec task runs can print `tool : warning : text`, which MSBuild raises without a code.
        var row = DiagnosticRows.Join(Build(Raised("warning", "", "EXEC", 0, "the generator skipped 2 files")), []).Single();
        Assert.AreEqual(("warning", "", "", "build only"), (row.Level, row.Code, row.Path, row.Where));
        Assert.AreEqual("a task or a tool of the build, which gives this message no ID", row.Origin);

        // MSBuild takes the name before the first colon of such a line for the file. A name without a folder, an
        // extension and a line is the tool's; it stays in the message and is no path below the project.
        var linker = Build(Raised("warning", "", "ld", 0, "ignoring duplicate libraries: '-lc++'")).Single();
        Assert.AreEqual(("", "ld: ignoring duplicate libraries: '-lc++'"), (linker.Path, linker.Message));
        // With a line it is a file, also without an extension.
        Assert.AreEqual(("App/Dockerfile", 12), Build(Raised("warning", "DL3008", "Dockerfile", 12, "Pin versions")).Select(finding => (finding.Path, finding.Line)).Single());
    }

    [TestMethod]
    public void Sources_NameTheToolBehindEachIdPrefix()
    {
        Assert.AreEqual("C# compiler", DiagnosticSources.Of("CS8803"));
        Assert.Contains("code analysis", DiagnosticSources.Of("CA1050"));
        Assert.Contains("code-style", DiagnosticSources.Of("IDE0005"));
        Assert.Contains("ILLink", DiagnosticSources.Of("IL3050"));
        Assert.Contains("library analyzer", DiagnosticSources.Of("SYSLIB1045"));
        Assert.AreEqual(".NET SDK", DiagnosticSources.Of("NETSDK1138"));
        Assert.AreEqual("NuGet restore", DiagnosticSources.Of("NU1603"));
        Assert.AreEqual("MSBuild", DiagnosticSources.Of("MSB3277"));
        Assert.Contains("package", DiagnosticSources.Of("AL0001"));
        Assert.Contains("package", DiagnosticSources.Of("MA0004"));
    }

    [TestMethod]
    public void Sources_ReadRiderRuleIds()
    {
        Assert.AreEqual(("compiler", "CS8655"), DiagnosticSources.RiderKind("CSharpWarnings::CS8655"));
        // Several compiler warnings under one name, as jb 2026.3.1 has six.
        Assert.AreEqual(("compiler", "CS1574,CS1584,CS1581,CS1580"), DiagnosticSources.RiderKind("CSharpWarnings::CS1574,CS1584,CS1581,CS1580"));
        Assert.AreEqual(("compiler", "BC42105,BC42106,BC42107"), DiagnosticSources.RiderKind("VBWarnings::BC42105,BC42106,BC42107"));
        Assert.AreEqual(("inspection", "Some,Thing"), DiagnosticSources.RiderKind("CSharpWarnings::Some,Thing"));
        Assert.AreEqual(("compiler-error", ""), DiagnosticSources.RiderKind(".CSharpErrors"));
        Assert.AreEqual(("roslyn", "CA1050"), DiagnosticSources.RiderKind("CA1050"));
        Assert.AreEqual(("inspection", "RedundantUsingDirective"), DiagnosticSources.RiderKind("RedundantUsingDirective"));
    }

    [TestMethod]
    public void KnownFalseFindings_FollowTheVersionInTheSarifName()
    {
        foreach (var version in new[] { "10.0", "2025.3.9", "2026.2.10", "2026.3", "2026.3.0.0" })
        {
            var note = InspectCodeNotes.KnownFalseFindings($"JetBrains Inspect Code {version}", pinned: false);
            Assert.DoesNotContain("\n", note);
            foreach (var fragment in new[] { "closed", ".CSharpErrors", "CS8509", "ArrangeTypeModifiers", "RSRP-505432", "CS8655",
                         "RSRP-505479", "RSRP-505485", "with(...)", "RSRP-505490", "dotnet tool update -g JetBrains.ReSharper.GlobalTools" })
                Assert.Contains(fragment, note);
        }
        foreach (var version in new[] { "2026.3.0.1", "2026.3.0.2" })
        {
            var note = InspectCodeNotes.KnownFalseFindings($"JetBrains Inspect Code {version}", pinned: false);
            Assert.Contains("CS8655 on switch expressions over C# 15 unions (RSRP-505479, RSRP-505485)", note);
            Assert.Contains("RSRP-505490", note);
            Assert.DoesNotContain("RSRP-505432", note);
        }
        foreach (var version in new[] { "2026.3.1", "2026.3.1.1" })
        {
            var note = InspectCodeNotes.KnownFalseFindings($"JetBrains Inspect Code {version}", pinned: false);
            Assert.Contains("with(...)", note);
            Assert.Contains("RSRP-505490", note);
            Assert.DoesNotContain("RSRP-505432", note);
            Assert.DoesNotContain("RSRP-505479", note);
        }
        foreach (var version in new[] { "2026.3.2", "2026.3.2.1", "2026.10", "unknown" })
            Assert.AreEqual("", InspectCodeNotes.KnownFalseFindings($"JetBrains Inspect Code {version}", pinned: false));
    }

    [TestMethod]
    public void KnownFalseFindings_NameTheUpdateThatMatchesWhereJbComesFrom()
    {
        // A jb pinned in the repository is raised in its tool manifest, not in the global tools.
        var pinned = InspectCodeNotes.KnownFalseFindings("JetBrains Inspect Code 2026.3.0.2", pinned: true);
        Assert.Contains("`dotnet tool update JetBrains.ReSharper.GlobalTools`", pinned);
        // One update command when the version line gives it.
        var silent = InspectCodeNotes.KnownFalseFindings("JetBrains Inspect Code 2026.3", pinned: false, updateHint: false);
        Assert.Contains("RSRP-505432", silent);
        Assert.DoesNotContain("dotnet tool update", silent);
    }

    [TestMethod]
    public void RiderOnlyCompilerErrors_AreNamedWithTheirLikelyCause()
    {
        // `ref warnings` builds the solution in place before Rider reads it, and jb judges only what the build
        // compiles. After a build without an error a compiler error that only Rider reports is jb's reading of code
        // the compiler accepts, as `c ? dictionary : [with(comparer)]` was for jb 2026.3.1 (fixed in 2026.3.2).
        var error = new DiagnosticRow("error", "compiler error", "A.cs", 3, "Cannot resolve symbol 'Stage'", false, true, "compiler-error", "", "");
        var both = new DiagnosticRow("error", "CS0103", "B.cs", 4, "The name 'x' does not exist", true, true, "compiler-error", "", "");
        var lag = new DiagnosticRow("error", "compiler error", "C.cs", 5, "There is no target type for the collection expression", false, true, "compiler-error", "", "");
        Assert.AreEqual(2, InspectCodeNotes.RiderOnlyErrorCount([error, both, lag]));
        Assert.AreEqual("Rider reports 2 compiler errors where the build, which succeeded, reports none: jb most likely misreads code the compiler "
            + "accepts at these places (a jb defect). They count as errors, as Rider shows them: write that code in a form both engines accept, "
            + "or raise jb once a release reads it.", InspectCodeNotes.RiderOnlyErrors([error, both, lag], true));
        Assert.Contains("Rider reports 1 compiler error where the build, which succeeded, reports none", InspectCodeNotes.RiderOnlyErrors([lag], true));
        Assert.Contains("It counts as an error, as Rider shows it", InspectCodeNotes.RiderOnlyErrors([lag], true));
        Assert.AreEqual((0, ""), (InspectCodeNotes.RiderOnlyErrorCount([both]), InspectCodeNotes.RiderOnlyErrors([both], true)));
        // Where jb inspected code that no build compiled, or lacks outputs it reads, the note says what else can explain them.
        Assert.AreEqual("Rider reports 2 compiler errors where the build, which succeeded, reports none. What a note here names can explain them: "
            + "code that no build compiled, or outputs jb could not read; otherwise jb most likely misreads code the compiler accepts (a jb defect). "
            + "They count as errors, as Rider shows them.", InspectCodeNotes.RiderOnlyErrors([error, lag], true, compiled: false));
        // After a failed build the outputs Rider reads can be missing, and the note says so for the names it cannot resolve.
        Assert.Contains("Rider can't resolve 2 names where the build reports no error. The build failed", InspectCodeNotes.RiderOnlyErrors([error, error, lag], false));
        Assert.AreEqual("", InspectCodeNotes.RiderOnlyErrors([lag], false));
    }

    [TestMethod]
    public void Join_MarksWhereEachDiagnosticWasSeen()
    {
        var build = Build(
            Raised("error", "CS8803", "/repo/App/Test.cs", 78, "Top-level statements must precede namespace and type declarations."),
            Raised("warning", "CS0168", "/repo/App/Test.cs", 5, "The variable 'x' is declared but never used"));
        var rider = Rider(
            (".CSharpErrors", "error", "App/Test.cs", 78, "Top-level statements must precede namespace and type declarations"),
            ("CSharpWarnings::CS8655", "warning", "App/Test.cs", 94, "The 'switch' expression does not handle some null inputs"),
            ("InconsistentNaming", "warning", "App/Program.cs", 10, "Name 'Cap' does not match rule 'Local constants'."));
        var rows = DiagnosticRows.Join(build, rider).ToDictionary(row => row.Code);

        Assert.AreEqual("build + Rider", rows["CS8803"].Where);
        Assert.AreEqual("C# compiler", rows["CS8803"].Origin);
        Assert.AreEqual("Rider only", rows["CS8655"].Where);
        Assert.Contains("Rider's own copy", rows["CS8655"].Origin);
        Assert.Contains("does not report", rows["CS8655"].Note);
        Assert.AreEqual("build only", rows["CS0168"].Where);
        Assert.AreEqual("", rows["CS0168"].Note);
        var naming = rows["InconsistentNaming"];
        Assert.AreEqual(("App/Program.cs", "ConstraintViolation"), (naming.Path, naming.Category));
        Assert.Contains("ReSharper inspection", naming.Origin);
        Assert.EndsWith("/InconsistentNaming.html", naming.Help);
        // Errors come first, then each rule in ordinal order.
        CollectionAssert.AreEqual(new[] { "CS8803", "CS0168", "CS8655", "InconsistentNaming" }, DiagnosticRows.Join(build, rider).Select(row => row.Code).ToArray());
    }

    [TestMethod]
    public void Join_KeepsHighestSeverity_WhenBuildAndRiderDisagree()
    {
        var build = Build(
            Raised("error", "CA1050", "/repo/App/Test.cs", 10, "Declare types in namespaces"),
            Raised("warning", "CS0168", "/repo/App/Test.cs", 20, "Unused local"));
        var rider = Rider(
            ("CA1050", "warning", "App/Test.cs", 10, "Declare types in namespaces"),
            ("CSharpWarnings::CS0168", "note", "App/Test.cs", 20, "Unused local"));

        var rows = DiagnosticRows.Join(build, rider).ToDictionary(row => row.Code);

        Assert.AreEqual("error", rows["CA1050"].Level, "Build error must not be downgraded to Rider warning.");
        Assert.AreEqual("warning", rows["CS0168"].Level, "Build warning must not be downgraded to Rider note.");
    }

    [TestMethod]
    public void Sarif_ConvertsAbsoluteFileUri_WhenUriBaseIdIsOmitted()
    {
        var uri = new Uri(Root + "/").AbsoluteUri + "App/Program.cs";
        var sarif = $$"""
            {
              "runs": [{
                "tool": { "driver": { "fullName": "JetBrains Inspect Code 2026.3.2", "rules": [] } },
                "results": [{
                  "ruleId": "CA1050",
                  "level": "warning",
                  "message": { "text": "Declare types in namespaces" },
                  "locations": [{
                    "physicalLocation": {
                      "artifactLocation": { "uri": "{{uri}}" },
                      "region": { "startLine": 12 }
                    }
                  }]
                }]
              }]
            }
            """;

        var parsed = InspectCodeSarif.Parse(sarif, Root);
        var finding = parsed.Findings.Single();
        Assert.AreEqual("App/Program.cs", finding.Path);
        Assert.AreEqual(12, finding.Line);
    }

    [TestMethod]
    public void Join_ARoslynRuleThatOnlyRiderRunsSaysWhyTheBuildIsSilent()
    {
        var row = DiagnosticRows.Join([], Rider(("CA1822", "note", "A.cs", 3, "Member 'M' does not access instance data"))).Single();
        Assert.AreEqual("Rider only", row.Where);
        Assert.AreEqual(".NET code analysis, built into the SDK, run inside Rider", row.Origin);
        Assert.Contains("severity is below warning", row.Note);
        var error = DiagnosticRows.Join([], Rider((".CSharpErrors", "error", "A.cs", 3, "Cannot resolve symbol 'X'"))).Single();
        Assert.AreEqual(("compiler error", "compiler error as Rider parses the code"), (error.Code, error.Origin));
    }

    [TestMethod]
    public void Join_CountsRepeatedHighlightsAtOnePlace()
    {
        var row = DiagnosticRows.Join([], Rider(("InconsistentNaming", "warning", "A.cs", 3, "same"), ("InconsistentNaming", "warning", "A.cs", 3, "same"))).Single();
        Assert.AreEqual(2, row.Count);
    }

    [TestMethod]
    public void Join_NamingAliasesShareOneRowOnlyAtTheSameFileAndLine()
    {
        var build = Build(Raised("warning", "IDE1006", "/repo/A.cs", 8, "Missing prefix: 's_'", "/repo/App.csproj"));
        var native = ("InconsistentNaming", "note", "A.cs", 8, "Name 'Lock' does not match rule 'static_fields_should_have_prefix'.");
        var ide = ("IDE1006", "warning", "A.cs", 8, "Missing prefix: 's_'");
        (string, string, string, int, string)[][] sameLine = [[native], [native, ide], [ide, native], [native, ide, native]];
        foreach (var reported in sameLine)
        {
            var rows = DiagnosticRows.Join(build, Rider([.. reported, ("InconsistentNaming", "warning", "B.cs", 8, "other file"), ("InconsistentNaming", "note", "A.cs", 9, "other line")]));
            var shared = rows.Single(row => row.InBuild);
            Assert.AreEqual(("IDE1006", 1, "warning", "build + Rider"), (shared.Code, shared.Count, shared.Level, shared.Where));
            Assert.Contains("static_fields_should_have_prefix", shared.Message);
            Assert.HasCount(3, rows);
            Assert.IsTrue(rows.Where(row => !row.InBuild).All(row => row.Code == "InconsistentNaming"));
        }
        var riderOnly = DiagnosticRows.Join([], Rider(ide, native)).Single();
        Assert.AreEqual(("IDE1006", "Rider only", 1), (riderOnly.Code, riderOnly.Where, riderOnly.Count));
    }

    [TestMethod]
    public void NamingDefaults_QuoteOnlyBuiltInRulesSeenInNamingFindings()
    {
        const string builtIn = "Name 's_good' does not match rule 'Static fields (private)'.";
        const string own = "Name 'Lock' does not match rule 'static_fields_should_have_prefix'.";
        var note = InspectCodeNotes.NamingDefaults(Rider(("InconsistentNaming", "warning", "A.cs", 1, builtIn),
            ("InconsistentNaming", "warning", "B.cs", 2, builtIn), ("InconsistentNaming", "note", "C.cs", 3, own)));
        Assert.AreEqual(note.IndexOf("Static fields (private)", StringComparison.Ordinal), note.LastIndexOf("Static fields (private)", StringComparison.Ordinal));
        Assert.Contains("Static fields (private)", note);
        Assert.Contains("NamingConvention.editorconfig", note);
        Assert.DoesNotContain("static_fields_should_have_prefix", note);
        Assert.AreEqual("", InspectCodeNotes.NamingDefaults(Rider(("InconsistentNaming", "note", "C.cs", 3, own), ("Other", "warning", "A.cs", 1, builtIn))));
        Assert.Contains("Local constants", InspectCodeNotes.NamingDefaults(Rider(("InconsistentNaming", "warning", "C.cs", 4, "Name 'X' does not match rule 'Local constants'."))));
    }

    [TestMethod]
    public void RiderVersion_ReadsTheVersionOfTheInstalledApp()
    {
        var folder = Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "rider-" + Guid.NewGuid().ToString("N"))).FullName;
        var app = Path.Combine(folder, "Rider.app");
        Directory.CreateDirectory(Path.Combine(app, "Contents"));
        File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>CFBundleName</key>
              <string>Rider</string>
              <key>CFBundleShortVersionString</key>
              <string>2026.3.0.2</string>
              <key>CFBundleVersion</key>
              <string>RD-263.1234</string>
            </dict>
            </plist>
            """);
        Assert.AreEqual("2026.3.0.2", InspectCodeNotes.RiderVersion([Path.Combine(folder, "Missing.app"), app]));
        Assert.AreEqual("", InspectCodeNotes.RiderVersion([Path.Combine(folder, "Missing.app")]));
        File.WriteAllBytes(Path.Combine(app, "Contents", "Info.plist"), [.. "bplist00"u8, 0, 1, 2, 3]);
        Assert.AreEqual("", InspectCodeNotes.RiderVersion([app]));
    }

    [TestMethod]
    public void VersionGap_SpeaksOnlyWhenJbAndRiderDiffer()
    {
        Assert.AreEqual("", InspectCodeNotes.VersionGap("JetBrains Inspect Code 2026.3.0.2", "2026.3.0.2", pinned: false));
        Assert.AreEqual("", InspectCodeNotes.VersionGap("JetBrains Inspect Code 2026.3", "2026.3.0", pinned: false));
        Assert.AreEqual("", InspectCodeNotes.VersionGap("JetBrains Inspect Code", "2026.3.0.2", pinned: false));
        Assert.AreEqual("", InspectCodeNotes.VersionGap("JetBrains Inspect Code 2026.3.0.2", "", pinned: false));
        var older = InspectCodeNotes.VersionGap("JetBrains Inspect Code 2026.3", "2026.3.0.2", pinned: false);
        Assert.Contains("jb 2026.3 is older than Rider 2026.3.0.2", older);
        Assert.Contains("dotnet tool update -g JetBrains.ReSharper.GlobalTools --version 2026.3.0.2", older);
        Assert.Contains("dotnet tool update JetBrains.ReSharper.GlobalTools --version 2026.3.0.2",
            InspectCodeNotes.VersionGap("JetBrains Inspect Code 2026.3", "2026.3.0.2", pinned: true));
        Assert.Contains("update Rider in JetBrains Toolbox", InspectCodeNotes.VersionGap("JetBrains Inspect Code 2026.3.1", "2026.3.0.2", pinned: false));
    }

    [TestMethod]
    public void Target_PrefersSlnxAndRefusesAmbiguity()
    {
        var folder = Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "target-" + Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(folder, "App.csproj"), "");
        Assert.AreEqual("App.csproj", Path.GetFileName(WarningsInspector.ResolveTarget(folder, folder)));
        File.WriteAllText(Path.Combine(folder, "App.sln"), "");
        Assert.AreEqual("App.sln", Path.GetFileName(WarningsInspector.ResolveTarget(".", folder)));
        File.WriteAllText(Path.Combine(folder, "App.slnx"), "");
        Assert.AreEqual("App.slnx", Path.GetFileName(WarningsInspector.ResolveTarget(folder, folder)));
        Assert.AreEqual("App.csproj", Path.GetFileName(WarningsInspector.ResolveTarget("App.csproj", folder)));
        File.WriteAllText(Path.Combine(folder, "Other.slnx"), "");
        var ambiguous = Assert.ThrowsExactly<InspectionException>(() => WarningsInspector.ResolveTarget(folder, folder));
        Assert.AreEqual("ambiguous-project", ambiguous.Code);
        Assert.HasCount(2, ambiguous.Candidates!);
        Assert.AreEqual("path-not-found", Assert.ThrowsExactly<InspectionException>(() => WarningsInspector.ResolveTarget("missing", folder)).Code);
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "");
        Assert.AreEqual("invalid-argument", Assert.ThrowsExactly<InspectionException>(() => WarningsInspector.ResolveTarget("notes.txt", folder)).Code);
        var empty = Directory.CreateDirectory(Path.Combine(folder, "empty")).FullName;
        Assert.AreEqual("project-not-found", Assert.ThrowsExactly<InspectionException>(() => WarningsInspector.ResolveTarget(empty, folder)).Code);
    }

    [TestMethod]
    public void Sarif_AReportThatIsNoCompletedRunIsAnError()
    {
        Assert.AreEqual("invalid-artifact", Assert.ThrowsExactly<InspectionException>(() => InspectCodeSarif.Parse("not json", Root)).Code);
        Assert.AreEqual("invalid-artifact", Assert.ThrowsExactly<InspectionException>(() => InspectCodeSarif.Parse("""{"runs": []}""", Root)).Code);
        Assert.AreEqual("invalid-artifact", Assert.ThrowsExactly<InspectionException>(() => InspectCodeSarif.Parse("""{"runs": [{"tool": {}}]}""", Root)).Code);
        Assert.AreEqual("inspection-failed", Assert.ThrowsExactly<InspectionException>(() => InspectCodeSarif.Parse(
            """{"runs": [{"results": [], "invocations": [{"executionSuccessful": false}]}]}""", Root)).Code);
        var empty = InspectCodeSarif.Parse("""{"runs": [{"results": [], "invocations": [{"executionSuccessful": true}]}]}""", Root);
        Assert.AreEqual((InspectCodeSarif.DefaultToolName, 0), (empty.ToolName, empty.Findings.Count));
    }

    [TestMethod]
    public void Sarif_AResultWithoutALevelTakesItsRulesDefault()
    {
        var findings = InspectCodeSarif.Parse("""
            {"runs": [{"tool": {"driver": {"rules": [{"id": "UnusedMember.Global", "defaultConfiguration": {"level": "note"}}]}},
              "results": [{"ruleId": "UnusedMember.Global", "message": {"text": "a"}},
                          {"ruleId": "Unlisted", "message": {"text": "b"}},
                          {"ruleId": "Unlisted", "kind": "pass", "message": {"text": "c"}}]}]}
            """, Root).Findings;
        CollectionAssert.AreEqual(new[] { "note", "warning", "none" }, findings.Select(finding => finding.Level).ToArray());
        Assert.AreEqual(("", 0), (findings[0].Path, findings[0].Line));
    }

    [TestMethod]
    public void Sarif_RidersInspectionNamesForCompilerWarningsCarryTheCompilersId()
    {
        // jb 2026.3.1 reports CS0168 as UnusedVariable.Compiler; its help page is the compiler's.
        var rider = InspectCodeSarif.Parse("""
            {"runs": [{"tool": {"driver": {"rules": [
                {"id": "UnusedVariable.Compiler", "helpUri": "https://learn.microsoft.com/en-us/dotnet/csharp/misc/cs0168",
                 "relationships": [{"target": {"id": "CSHARP.CompilerWarnings"}}, {"target": {"id": "VBASIC.CompilerWarnings"}}]},
                {"id": "UnusedMember.Local", "helpUri": "https://www.jetbrains.com/help/resharper/UnusedMember.Local.html",
                 "relationships": [{"target": {"id": "CSHARP.CodeRedundancy"}}]}]}},
              "results": [
                {"ruleId": "UnusedVariable.Compiler", "level": "warning", "message": {"text": "Local variable 'x' is never used"},
                 "locations": [{"physicalLocation": {"artifactLocation": {"uri": "A.cs"}, "region": {"startLine": 12}}}]},
                {"ruleId": "UnusedMember.Local", "level": "warning", "message": {"text": "Method 'M' is never used"},
                 "locations": [{"physicalLocation": {"artifactLocation": {"uri": "A.cs"}, "region": {"startLine": 20}}}]}]}]}
            """, Root).Findings;
        Assert.AreEqual(("compiler", "CS0168"), (rider[0].RiderKind, rider[0].Code));
        Assert.AreEqual(("inspection", "UnusedMember.Local"), (rider[1].RiderKind, rider[1].Code));

        var joined = DiagnosticRows.Join(Build(Raised("warning", "CS0168", "/repo/A.cs", 12, "The variable 'x' is declared but never used", "/repo/A.csproj")), rider);
        Assert.HasCount(2, joined);
        Assert.AreEqual(("CS0168", "build + Rider", "C# compiler"), (joined[0].Code, joined[0].Where, joined[0].Origin));
        Assert.AreEqual("Rider's own copy of compiler diagnostic CS0168", DiagnosticRows.Join([], rider)[0].Origin);
    }

    [TestMethod]
    public void Join_ARiderFindingThatListsSeveralCompilerCodesIsTheBuildsFindingOfOneOfThem()
    {
        const string list = "CSharpWarnings::CS1574,CS1584,CS1581,CS1580";
        var rider = Rider((list, "warning", "A.cs", 3, "Cannot resolve symbol 'Missing'"), (list, "warning", "A.cs", 9, "Cannot resolve symbol 'Gone'"),
            (list, "warning", "A.cs", 9, "Syntax error in the reference"), (list, "warning", "A.cs", 20, "Cannot resolve symbol 'Other'"));
        var build = Build(
            Raised("warning", "CS1574", "/repo/A.cs", 3, "XML comment has cref attribute 'Missing' that could not be resolved", "/repo/A.csproj"),
            // Two references on one line, and the compiler has another code for each.
            Raised("warning", "CS1574", "/repo/A.cs", 9, "XML comment has cref attribute 'Gone' that could not be resolved", "/repo/A.csproj"),
            Raised("warning", "CS1584", "/repo/A.cs", 9, "XML comment has syntactically incorrect cref attribute 'Gone('", "/repo/A.csproj"));
        var rows = DiagnosticRows.Join(build, rider);

        CollectionAssert.AreEqual(new[] { "CS1574 3 build + Rider", "CS1574 9 build + Rider", "CS1574,CS1584,CS1581,CS1580 20 Rider only", "CS1584 9 build + Rider" },
            rows.Select(row => $"{row.Code} {row.Line} {row.Where}").ToArray());
        Assert.IsTrue(rows.Where(row => row.InBuild).All(row => row.Origin == "C# compiler"));
        // Where the compiler is silent, the row keeps the name Rider gives the group.
        var alone = rows.Single(row => !row.InBuild);
        Assert.AreEqual("Rider's own copy of the compiler diagnostics CS1574, CS1584, CS1581, CS1580", alone.Origin);
        Assert.Contains("the compiler does not report this here", alone.Note);
    }

    // Recorded with SDK 11.0.101 and jb 2026.3.1 from the solution that Recorded/warnings/README.md describes, the
    // build on 2026-12-10, through RefTrace's logger, and Rider's report, without solution-wide analysis, on the
    // same day; only the folder of the solution was renamed to /repo.
    [TestMethod]
    public void Recorded_OutputOfTheRealEnginesJoinsAsTheSolutionWasWritten()
    {
        var build = BuildEvents.Parse(Recorded("sample.build.jsonl", Root), Root);
        var report = InspectCodeSarif.Parse(Recorded("sample.sarif", Root), Root);
        Assert.HasCount(5, build);
        Assert.AreEqual("JetBrains Inspect Code 2026.3.1", report.ToolName);
        Assert.AreEqual("2026.3.1", InspectCodeNotes.ToolVersion(report.ToolName));
        var recordedNote = InspectCodeNotes.KnownFalseFindings(report.ToolName, pinned: true);
        Assert.Contains("RSRP-505490", recordedNote);
        Assert.Contains("dotnet tool update JetBrains.ReSharper.GlobalTools", recordedNote);
        Assert.DoesNotContain("RSRP-505432", recordedNote);
        Assert.DoesNotContain("RSRP-505479", recordedNote);

        var rows = DiagnosticRows.Join(build, report.Findings);
        string Seen(string code) => string.Join(" | ", rows.Where(row => row.Code == code).Select(row => $"{row.Path}:{row.Line} {row.Level} {row.Where}"));
        // Compiler warnings, which Rider repeats in its own implementation: one under the compiler's ID, one as
        // the inspection UnusedVariable.Compiler.
        Assert.AreEqual("App/Worker.cs:13 warning build + Rider", Seen("CS8600"));
        Assert.AreEqual("App/Worker.cs:12 warning build + Rider", Seen("CS0168"));
        Assert.AreEqual("Local variable 'x' is never used", rows.Single(row => row.Code == "CS0168").Message);
        // An SDK analyzer raised to warning in .editorconfig: the build reports it, and Rider runs it too.
        Assert.AreEqual("App/Worker.cs:10 warning build + Rider | App/Worker.cs:18 warning build + Rider", Seen("CA1822"));
        Assert.EndsWith("/quality-rules/ca1822", rows.First(row => row.Code == "CA1822").Help);
        // The naming rule of .editorconfig: the build's ID with Rider's message, which names the rule.
        Assert.AreEqual("App/Worker.cs:8 warning build + Rider", Seen("IDE1006"));
        Assert.AreEqual("Name 'Lock' does not match rule 'static_fields_should_have_prefix'. Suggested name is 's_lock'.", rows.Single(row => row.Code == "IDE1006").Message);
        // Rider's own inspections, which no build runs; one of them from a built-in naming rule.
        Assert.AreEqual("App/Worker.cs:2 warning Rider only", Seen("RedundantUsingDirective"));
        Assert.Contains("ReSharper inspection", rows.Single(row => row.Code == "RedundantUsingDirective").Origin);
        Assert.AreEqual("CodeRedundancy", rows.Single(row => row.Code == "RedundantUsingDirective").Category);
        Assert.AreEqual("App/Worker.cs:14 warning Rider only", Seen("InconsistentNaming"));
        Assert.Contains("(Local constants)", InspectCodeNotes.NamingDefaults(report.Findings));
        // Without solution-wide analysis the .Global inspections, here three suggestions that nothing uses the
        // class and its methods, are not in the report.
        Assert.IsFalse(rows.Any(row => row.Code.EndsWith(".Global", StringComparison.Ordinal)));
        Assert.HasCount(7, rows);
        Assert.AreEqual(0, InspectCodeNotes.RiderOnlyErrorCount(rows));
    }

    // Recorded on 2026-12-10 with SDK 11.0.101 and jb 2026.3.1 from the second solution of
    // Recorded/warnings/README.md: a library for netstandard2.0 that sets IsTrimmable and has two references in
    // XML comments that do not resolve. RefTrace 0.17.1 listed its three findings as six.
    [TestMethod]
    public void Recorded_AMessageOfTwoLinesAndRidersGroupOfCompilerCodesAreOneFindingEach()
    {
        var build = BuildEvents.Parse(Recorded("shapes.build.jsonl", Root), Root);
        var report = InspectCodeSarif.Parse(Recorded("shapes.sarif", Root), Root);
        // MSBuild raised NETSDK1212 in the restore and in the build, each time with its message of two lines.
        var trimming = build.Single(finding => finding.Code == "NETSDK1212");
        Assert.AreEqual(("Lib/Lib.csproj", 0, "Microsoft.NET.Sdk.FrameworkReferenceResolution.targets:121"), (trimming.Path, trimming.Line, trimming.RaisedIn));
        CollectionAssert.AreEqual(new[]
        {
            "IsTrimmable and EnableTrimAnalyzer are not supported for the target framework. Consider multi-targeting to a supported framework to enable trimming, and set IsTrimmable only for the supported frameworks. For example:",
            "<IsTrimmable Condition=\"$([MSBuild]::IsTargetFrameworkCompatible('$(TargetFramework)', 'net8.0'))\">true</IsTrimmable>"
        }, trimming.Message.Split('\n'));
        // Rider reports the two references under one ID that lists four compiler codes.
        Assert.IsTrue(report.Findings.All(finding => finding is { Code: "CS1574,CS1584,CS1581,CS1580", RiderKind: "compiler" }));

        var rows = DiagnosticRows.Join(build, report.Findings);
        CollectionAssert.AreEqual(new[]
        {
            "CS1574 Lib/Worker.cs:3 build + Rider Cannot resolve symbol 'Missing'",
            "CS1574 Lib/Worker.cs:6 build + Rider Cannot resolve symbol 'Gone'",
            "NETSDK1212 Lib/Lib.csproj:0 build only IsTrimmable and EnableTrimAnalyzer are not supported for the target framework. Consider multi-targeting to a supported framework to enable trimming, and set IsTrimmable only for the supported frameworks. For example:"
        }, rows.Select(row => $"{row.Code} {row.Path}:{row.Line} {row.Where} {row.Message.Split('\n')[0]}").ToArray());
        Assert.IsTrue(rows.All(row => row.Level == "warning"));
    }

    [TestMethod]
    public void Sarif_UnescapesPercentEncodedPathWithoutFileScheme()
    {
        var rawPath = $"{Root}/My%20App/Worker.cs";
        var sarif = $$"""
            {
              "runs": [
                {
                  "tool": { "driver": { "name": "JetBrains Inspect Code 2026.3.2", "rules": [] } },
                  "results": [
                    {
                      "ruleId": "CS0168",
                      "level": "warning",
                      "message": { "text": "unused" },
                      "locations": [
                        {
                          "physicalLocation": {
                            "artifactLocation": { "uri": "{{rawPath.Replace("\\", "\\\\")}}" },
                            "region": { "startLine": 7 }
                          }
                        }
                      ]
                    }
                  ]
                }
              ]
            }
            """;

        var report = InspectCodeSarif.Parse(sarif, Root);
        var finding = report.Findings.Single();
        Assert.AreEqual("My App/Worker.cs", finding.Path);
    }

    [TestMethod]
    public void Join_KeepsHighestSeverityIde1006WhenPairedWithInconsistentNaming()
    {
        var rider = Rider(
            ("IDE1006", "warning", "App/Code.cs", 5, "Naming rule violation: Bad_a"),
            ("IDE1006", "note", "App/Code.cs", 5, "Naming rule violation: bad_b"),
            ("InconsistentNaming", "note", "App/Code.cs", 5, "Name 'Bad_a' does not match rule"));

        var row = Assert.ContainsSingle(DiagnosticRows.Join([], rider));
        Assert.AreEqual("IDE1006", row.Code);
        Assert.AreEqual("warning", row.Level);
    }
}
