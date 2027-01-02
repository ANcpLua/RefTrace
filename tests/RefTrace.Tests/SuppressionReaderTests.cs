using RefTrace.Build;

namespace RefTrace.Tests;

// What `ref suppressions` reads from a repository's files without a build: the suppressions of a C# file, the
// annotation grammar, NoWarn entries, rule keys and accepted lines.
[TestClass]
public sealed class SuppressionReaderTests(TestContext context)
{
    private static IReadOnlyList<Suppression> Read(string text, string path = "Lib/Code.cs") => SourceSuppressions.Read(path, text).Suppressions;

    private static string[] Places(IEnumerable<Suppression> suppressions)
        => [.. suppressions.Select(suppression => $"{suppression.Form} {suppression.Id} {suppression.Line}")];

    [TestMethod]
    public void Pragmas_NameEachIdOnce_AndEndAtTheirRestore()
    {
        var found = Read("""
            namespace Lib;
            #pragma warning disable 612, cs618 // unavoidable until no net10.0: an obsolete API of net10.0
            class A { }
            #pragma warning restore 612
            #pragma warning disable
            class B { }
            #pragma warning restore
            """);

        CollectionAssert.AreEqual(new[] { "pragma CS0612 2", "pragma CS0618 2", "pragma * 5" }, Places(found));
        // A later disable of all IDs ends the region of one, and covers what follows itself.
        Assert.AreEqual((4, 5, 7), (found[0].EndLine, found[1].EndLine, found[2].EndLine));
        Assert.AreEqual("#pragma warning disable 612, cs618", found[0].Text);
        Assert.AreEqual("unavoidable until no net10.0: an obsolete API of net10.0", found[0].Annotation);
    }

    [TestMethod]
    public void SuppressionsInStringsAndComments_AreNone()
    {
        // The text of each form inside every kind of literal and comment, with braces and quotes that end a naive scan early.
        var found = Read(""""
            namespace Lib;
            /* #pragma warning disable CS0168
               [SuppressMessage("A", "CA1000")] */
            /// <c>#pragma warning disable CS0001</c>
            class A
            {
                string a = "#pragma warning disable CS0002 [SuppressMessage(\"A\", \"CA1001\")]";
                string b = @"
            #pragma warning disable CS0003
            // ReSharper disable All
            ";
                string c = $"{(true ? "}" : "{")} #pragma warning disable CS0004";
                string d = $$"""
                    {{"x"}} [SuppressMessage("A", "CA1002")]
                    #pragma warning disable CS0005
                    """;
                char e = '"';
                int[] f = [1, 2];
            }
            #pragma warning disable CS0006
            """");

        CollectionAssert.AreEqual(new[] { "pragma CS0006 20" }, Places(found));
    }

    [TestMethod]
    public void Attributes_CoverTheirDeclaration_AndAssemblyAttributesTheirTarget()
    {
        var (found, types) = SourceSuppressions.Read("Lib/Code.cs", """
            using System.Diagnostics.CodeAnalysis;
            [assembly: SuppressMessage("Performance", "CA1822", Scope = "member", Target = "~M:Lib.Code.Run~System.Int32")]
            namespace Lib
            {
                [Obsolete, System.Diagnostics.CodeAnalysis.SuppressMessageAttribute("Reliability", "CA2000:Dispose objects",
                    Justification = "refactor: " + "the caller takes ownership")]
                public partial class Code
                {
                    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "free text")]
                    public int Run()
                    {
                        return 1;
                    }

                    public int Value { get; } = 2;
                }
            }
            """);

        CollectionAssert.AreEqual(new[] { "attribute CA1822 2", "attribute CA2000 5", "attribute IL2026 9" }, Places(found));
        Assert.IsTrue(found[0].AssemblyLevel);
        Assert.AreEqual("~M:Lib.Code.Run~System.Int32", found[0].Target);
        // The attribute on the type covers the whole type, and every other part of it.
        Assert.AreEqual((16, "Lib.Code"), (found[1].EndLine, found[1].TypeName));
        Assert.AreEqual("refactor: the caller takes ownership", found[1].Justification);
        Assert.AreEqual("[SuppressMessageAttribute(\"Reliability\", \"CA2000:Dispose objects\")]", found[1].Text);
        Assert.AreEqual((13, (string?)null), (found[2].EndLine, found[2].TypeName));
        Assert.AreEqual("free text", found[2].Annotation);
        CollectionAssert.AreEqual(new[] { "Lib.Code 7-16" }, types.Select(type => $"{type.Name} {type.Start}-{type.End}").ToArray());
    }

    [TestMethod]
    public void Attributes_OnGenericMembersAndBaseLists_CoverTheBody_AndTypesTakeTheFileScopedNamespace()
    {
        // Found in review on 2026-12-11: a comma in a generic type or a base list ended the span at the header, and
        // the first type of a file-scoped namespace lost its namespace, so what they hid matched no attribute.
        var (found, types) = SourceSuppressions.Read("Lib/Code.cs", """
            namespace Lib;

            [SuppressMessage("Performance", "CA1822")]
            public partial class Worker : IFirst, ISecond
            {
                [SuppressMessage("Reliability", "CA2000")]
                public Dictionary<string, Stream> Open<TKey, TValue>() where TKey : class, new()
                {
                    return new();
                }
            }

            public enum Kind { [SuppressMessage("Usage", "CA2217")] First, Second }

            [SuppressMessage("ReSharper", "UnusedMember.Global")]
            public static class Unused { }
            """);

        CollectionAssert.AreEqual(new[] { "CA1822 3-11 Lib.Worker", "CA2000 6-10 ", "CA2217 13-13 ", "UnusedMember.Global 15-16 Lib.Unused" },
            found.Select(attribute => $"{attribute.Id} {attribute.Line}-{attribute.EndLine} {attribute.TypeName}").ToArray());
        CollectionAssert.AreEqual(new[] { "Lib.Worker", "Lib.Kind", "Lib.Unused" }, types.Select(type => type.Name).ToArray());
        // No build reports a ReSharper inspection, so nothing can measure such an attribute.
        Assert.IsNotNull(found[3].Unmeasurable);
        Assert.IsTrue(found.Take(3).All(attribute => attribute.Unmeasurable is null));
    }

    [TestMethod]
    public void APragmaInAnIfRegion_IsConditional_AndOnceCoversAnInitializer()
    {
        var found = Read("""
            #if NETSTANDARD2_0
            #pragma warning disable CA1849
            #endif
            #pragma warning disable CS0168
            class A
            {
                void M()
                {
                    // ReSharper disable once ObjectCreationAsStatement
                    var x = new Settings
                    {
                        Value = 1,
                    };
                }
            }
            """);

        CollectionAssert.AreEqual(new[] { "pragma CA1849 2", "pragma CS0168 4", "resharper ObjectCreationAsStatement 9" }, Places(found));
        Assert.AreEqual((true, false), (found[0].Conditional, found[1].Conditional));
        Assert.AreEqual(13, found[2].EndLine);
    }

    [TestMethod]
    public void Pragma_WithBlockComment_ParsesOnlyDiagnosticIdsAndKeepsAnnotation()
    {
        var found = Read("""
            #pragma warning disable CS0168 /* fixture: unused local is intentional */
            class A { void M() { int x; } }
            #pragma warning restore CS0168 /* end */
            #pragma warning disable CS0219 /* unavoidable until https://example.org/x: tracked upstream */
            #pragma warning disable CS0414 /* a */ /* b */
            #pragma warning disable /* a */ CS0618
            #pragma warning disable /* a */
            #pragma warning disable CS0649 /* a */, CS0169
            """);

        CollectionAssert.AreEqual(new[] { "CS0168", "CS0219", "CS0414", "CS0649" }, found.Select(s => s.Id).ToArray());
        Assert.AreEqual(3, found[0].EndLine);
        Assert.AreEqual("fixture: unused local is intentional", found[0].Annotation);
        Assert.AreEqual("unavoidable until https://example.org/x: tracked upstream", found[1].Annotation);
        Assert.AreEqual("a b", found[2].Annotation);
        Assert.AreEqual("a", found[3].Annotation);
    }

    [TestMethod]
    public void ReSharperComments_CoverTheNextStatement_OrARegion()
    {
        var found = Read("""
            class A
            {
                int M()
                {
                    // ReSharper disable once RedundantCast, ConvertToConstant.Local // unavoidable until jb > 2026.3.1: jb misreads it
                    var a = (int)
                        3;
                    // ReSharper disable All
                    var b = (int)4;
                    // ReSharper restore All
                    return a + b;
                }
            }
            """);

        CollectionAssert.AreEqual(new[] { "resharper ConvertToConstant.Local 5", "resharper RedundantCast 5", "resharper All 8" }, Places(found));
        Assert.AreEqual((true, 7), (found[0].Once, found[0].EndLine));
        Assert.AreEqual((false, 10), (found[2].Once, found[2].EndLine));
        Assert.AreEqual("unavoidable until jb > 2026.3.1: jb misreads it", found[0].Annotation);
        Assert.AreEqual("// ReSharper disable once RedundantCast, ConvertToConstant.Local", found[0].Text);
    }

    [TestMethod]
    public void GeneratedCode_IsKnownByItsNameOrItsFirstComment()
    {
        const string pragma = "#pragma warning disable CS0612\n";
        Assert.IsTrue(Read(pragma, "Lib/Resources.Designer.cs").Single().Generated);
        Assert.IsTrue(Read("// <auto-generated />\n" + pragma).Single().Generated);
        Assert.IsFalse(Read("class A { } // <auto-generated />\n" + pragma).Single().Generated);
    }

    [TestMethod]
    public void TheGrammar_ReadsEachKindAndTrigger()
    {
        var (annotation, problem) = Annotation.Find(
            "Unavoidable until DuckDB.NET.Data > 1.5.6.1 or jb >= 2026.3.2 or no netstandard2.0 or https://github.com/example/lib/issues/12"
            + " or youtrack.jetbrains.com/issue/RSRP-1: the package has no trim annotations")!.Value;

        Assert.IsNull(problem);
        Assert.AreEqual(("unavoidable", "the package has no trim annotations"), (annotation!.Kind, annotation.Reason));
        CollectionAssert.AreEqual(new[] { "version DuckDB.NET.Data > 1.5.6.1", "version jb >= 2026.3.2", "framework netstandard2.0",
                "issue https://github.com/example/lib/issues/12", "issue https://youtrack.jetbrains.com/issue/RSRP-1" },
            annotation.Triggers.Select(Describe).ToArray());

        // The comment's other lines: the annotation starts at its keyword and runs on. A refactor names its tracked item.
        var refactor = Annotation.Find("Owned by the fixture.\nrefactor until https://github.com/example/lib/pull/40: the builder\nbecomes IAsyncDisposable")!.Value.Annotation!;
        Assert.AreEqual(("refactor", "the builder becomes IAsyncDisposable"), (refactor.Kind, refactor.Reason));
        Assert.AreEqual("issue https://github.com/example/lib/pull/40", Describe(refactor.Triggers.Single()));

        // A fixture keeps the construct the tests read for good: no trigger, and the reason may hold colons.
        var fixture = Annotation.Find("Fixture: [Obsolete] without a message is the case the tests read: \"[obsolete] Plain\"")!.Value;
        Assert.IsNull(fixture.Problem);
        Assert.AreEqual(("fixture", "[Obsolete] without a message is the case the tests read: \"[obsolete] Plain\""), (fixture.Annotation!.Kind, fixture.Annotation.Reason));
        Assert.IsEmpty(fixture.Annotation.Triggers);
    }

    private static string Describe(Trigger trigger) => trigger.Kind switch
    {
        "version" => $"version {trigger.Name} {trigger.Operator} {trigger.Version}",
        "framework" => $"framework {trigger.Framework}",
        _ => $"issue {trigger.Url}"
    };

    [TestMethod]
    public void TextThatIsNoAnnotation_SaysWhy()
    {
        Assert.IsNull(Annotation.Find("Refactoring is planned"));
        Assert.IsNull(Annotation.Find("a test fixture owns it"));
        Assert.Contains("needs a trigger", Annotation.Find("unavoidable: the framework requires it")!.Value.Problem!);
        // A refactor without the issue or pull request that tracks it is no annotation.
        Assert.Contains("names the issue or pull request", Annotation.Find("refactor: the builder becomes IAsyncDisposable")!.Value.Problem!);
        Assert.Contains("names the issue or pull request", Annotation.Find("refactor until jb > 1.0: later")!.Value.Problem!);
        Assert.Contains("names the issue or pull request", Annotation.Find("refactor until the next release: later")!.Value.Problem!);
        Assert.Contains("\"Package ~ 2\" is no trigger", Annotation.Find("unavoidable until Package ~ 2: reason")!.Value.Problem!);
        Assert.Contains("needs a reason", Annotation.Find("refactor:")!.Value.Problem!);
        // A fixture waits for nothing, so a trigger makes it none, and it needs the reason the tests read the construct.
        Assert.Contains("fixture takes no trigger", Annotation.Find("fixture until jb > 1.0: the tests read it")!.Value.Problem!);
        Assert.Contains("fixture needs a reason", Annotation.Find("fixture:")!.Value.Problem!);
        Assert.Contains("does not read as `unavoidable until <trigger>: <reason>`, `refactor until <issue or pull request URL>: <change>` or `fixture: <what the tests read>`",
            Annotation.Find("unavoidable because the upstream API is wrong")!.Value.Problem!);
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(context.TestTempDirectory!, "reader-" + Guid.NewGuid().ToString("N"), name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [TestMethod]
    public void NoWarnEntries_TakeTheXmlCommentAboveOrAfterThem()
    {
        var project = Write("Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <!-- unavoidable until Microsoft.CodeAnalysis.Analyzers > 5.3.0: RS1041 for the second target framework -->
                <NoWarn>$(NoWarn);RS1041;1591</NoWarn>

                <!-- A comment a blank line above says nothing about the element. -->

                <NoWarn>$(NoWarn);CA2000</NoWarn> <!-- refactor: dispose the clients in the fixture -->
                <NoWarn>$(NoWarn);CA1822</NoWarn>
                <MSBuildWarningsAsMessages>$(MSBuildWarningsAsMessages);MSB3277</MSBuildWarningsAsMessages>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Some.Package" NoWarn="NU1608" />
                <ProjectReference Include="../Other/Other.csproj">
                  <NoWarn>NU1702</NoWarn>
                </ProjectReference>
              </ItemGroup>
            </Project>
            """);
        var root = Path.GetDirectoryName(Path.GetDirectoryName(project))!;
        var found = ProjectSuppressions.NoWarnEntries(project, root).ToArray();

        // MSBuildWarningsAsMessages and an item's NoWarn are suppressions too, which no build RefTrace runs measures.
        CollectionAssert.AreEqual(new[] { "nowarn RS1041 4", "nowarn CS1591 4", "nowarn CA2000 8", "nowarn CA1822 9", "msbuild MSB3277 10", "msbuild NU1608 13", "msbuild NU1702 14" },
            Places(found));
        Assert.IsTrue(found.Skip(4).All(entry => entry.Unmeasurable is not null));
        Assert.AreEqual("<PackageReference Some.Package> NoWarn NU1608", found[5].Text);
        Assert.IsTrue(found.All(entry => entry.InProjectFile && entry.Path == "Lib/Lib.csproj"));
        Assert.AreEqual("unavoidable until Microsoft.CodeAnalysis.Analyzers > 5.3.0: RS1041 for the second target framework", found[0].Annotation);
        Assert.AreEqual("refactor: dispose the clients in the fixture", found[2].Annotation);
        Assert.IsNull(found[3].Annotation);
    }

    [TestMethod]
    public void RuleKeys_LowerThanTheSharedSet_AreSuppressions()
    {
        var set = Write("set/Rules.editorconfig", """
            is_global = true
            global_level = 11
            dotnet_diagnostic.CA2000.severity = warning
            dotnet_diagnostic.IDE0066.severity = warning
            dotnet_diagnostic.CA1822.severity = none
            resharper_short_lived_http_client_highlighting = warning
            """);
        var own = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(set))!, "repo", ".editorconfig");
        Directory.CreateDirectory(Path.GetDirectoryName(own)!);
        File.WriteAllText(own, """
            root = true

            [*.cs]
            # unavoidable until no net10.0: generated parsers keep their switch statements
            dotnet_diagnostic.IDE0066.severity = suggestion
            dotnet_diagnostic.CA2000.severity = error
            dotnet_diagnostic.CA1822.severity = none

            [tests/**.cs]
            resharper_short_lived_http_client_highlighting = none

            [{**.g.cs,**/Gen/*.cs}]
            dotnet_diagnostic.CA2000.severity = none # generated code
            """);
        var root = Path.GetDirectoryName(own)!;
        var found = ProjectSuppressions.Lowered([own], [set], root).ToArray();

        CollectionAssert.AreEqual(new[] { "editorconfig IDE0066 5", "editorconfig short_lived_http_client 10", "editorconfig CA2000 13" }, Places(found));
        // A comment after the value is no part of it, and a wildcard inside braces matches.
        Assert.AreEqual("none", found[2].Value);
        Assert.IsTrue(ProjectSuppressions.AppliesTo(found[2], "src/Parser.g.cs"));
        Assert.IsTrue(ProjectSuppressions.AppliesTo(found[2], "src/Gen/Lexer.cs"));
        Assert.IsFalse(ProjectSuppressions.AppliesTo(found[2], "src/Lexer.cs"));
        Assert.AreEqual(("suggestion", "warning"), (found[0].Value, found[0].SetValue));
        Assert.AreEqual("unavoidable until no net10.0: generated parsers keep their switch statements", found[0].Annotation);
        Assert.IsTrue(ProjectSuppressions.AppliesTo(found[1], "tests/Unit/ClientTests.cs"));
        Assert.IsFalse(ProjectSuppressions.AppliesTo(found[1], "src/Client.cs"));
        Assert.IsTrue(ProjectSuppressions.AppliesTo(found[0], "src/Deep/Parser.cs"));
        Assert.AreEqual(ProjectSuppressions.InspectionKey("ShortLivedHttpClient"), ProjectSuppressions.InspectionKey(found[1].Id));
    }

    [TestMethod]
    public void RuleKeys_TheSetDoesNotDecide_CountWhenTheyLowerAWarningOrTurnARuleOff()
    {
        var set = Write("set/Rules.editorconfig", "is_global = true\ndotnet_diagnostic.CA1822.severity = warning\n");
        var own = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(set))!, "repo", ".editorconfig");
        Directory.CreateDirectory(Path.GetDirectoryName(own)!);
        File.WriteAllText(own, """
            root = true

            [*.cs]
            dotnet_diagnostic.CA2000.severity = suggestion
            dotnet_diagnostic.CA1859.severity = none
            dotnet_diagnostic.XX0001.severity = silent
            dotnet_diagnostic.XX0002.severity = suggestion
            dotnet_diagnostic.CS1591.severity = suggestion
            dotnet_diagnostic.CS8019.severity = suggestion
            dotnet_analyzer_diagnostic.category-Style.severity = none
            csharp_style_var_elsewhere = true:silent
            csharp_style_var_for_built_in_types = true:suggestion
            resharper_redundant_cast_highlighting = do_not_show

            [Generated/**.cs]
            generated_code = true
            """);
        var root = Path.GetDirectoryName(own)!;
        // The compiler's log gives CA2000 the default level warning and CA1859 note; nothing gives XX0001 or XX0002 one.
        // It has one of the compiler's own only with a finding: CS1591 is a warning, and CS8019, an unused using, is hidden.
        var found = ProjectSuppressions.Lowered([own], [set], root, new Dictionary<string, string> { ["CA2000"] = "warning", ["CA1859"] = "note" }).ToArray();

        // A warning lowered, and keys that turn a rule off whose default nothing tells; not a rule that is no warning.
        CollectionAssert.AreEqual(new[] { "editorconfig CA2000 4", "editorconfig XX0001 6", "editorconfig CS1591 8", "editorconfig category-style 10", "editorconfig csharp_style_var_elsewhere 11",
            "editorconfig redundant_cast 13", "editorconfig generated_code 16" }, Places(found));
        // The keys for many rules, code style and generated code are not measured.
        CollectionAssert.AreEqual(new[] { false, false, false, true, true, false, true }, found.Select(key => key.Unmeasurable is not null).ToArray());

        // A global rule file of the repository counts where the set decides a key and it wins by global_level.
        var ownGlobal = Write("repo2/Rules.globalconfig", "is_global = true\nglobal_level = 50\ndotnet_diagnostic.CA1822.severity = none\ndotnet_diagnostic.CA2000.severity = none\n");
        var lowerLevel = Write("repo3/Rules.globalconfig", "is_global = true\nglobal_level = 5\ndotnet_diagnostic.CA1822.severity = none\n");
        CollectionAssert.AreEqual(new[] { "editorconfig CA1822 3" }, Places(ProjectSuppressions.Lowered([ownGlobal], [set], Path.GetDirectoryName(ownGlobal)!, new Dictionary<string, string> { ["CA2000"] = "warning" })));
        Assert.IsEmpty(ProjectSuppressions.Lowered([lowerLevel], [Write("set2/Rules.globalconfig", "is_global = true\nglobal_level = 11\ndotnet_diagnostic.CA1822.severity = warning\n")],
            Path.GetDirectoryName(lowerLevel)!));
    }

    [TestMethod]
    public void AcceptedLines_NameTheirPackageAndVersion()
    {
        var file = Write("eng/accepted-warnings.json", """
            {
              "description": "Lines the code cannot remove.",
              "accepted": [
                { "code": "IL2104", "assembly": "DuckDB.NET.Data", "package": "DuckDB.NET.Data.Full", "version": "1.5.6.1",
                  "reason": "The package's assembly carries no trim annotations." },
                {
                  "code": "IL3053", "reason": "unavoidable until DuckDB.NET.Data.Full > 1.5.6.1: the same"
                }
              ]
            }
            """);
        var found = ProjectSuppressions.AcceptedLines(file, Path.GetDirectoryName(Path.GetDirectoryName(file))!).ToArray();

        CollectionAssert.AreEqual(new[] { "accepted IL2104 4", "accepted IL3053 6" }, Places(found));
        Assert.AreEqual(("DuckDB.NET.Data.Full", "1.5.6.1"), (found[0].Package, found[0].Version));
        Assert.AreEqual("eng/accepted-warnings.json", found[0].Path);
    }

    private static Suppression NoWarnOf(string id) => new(ProjectSuppressions.NoWarn, "Lib/Lib.csproj", 7, id, $"<NoWarn> {id}") { InProjectFile = true };

    private static SilencedFinding At(string code, string path, int line, string engine = "build") => new(code, path, line, "warning", "", engine);

    [TestMethod]
    public void Scope_IsTheNarrowestThatHoldsWhatItSilences_AndANarrowerFormIsNamed()
    {
        // NoWarn reaches the project: one line is one place, one file one file, several files a section each or the set.
        Assert.AreEqual((SuppressionScope.Place, "`#pragma warning disable CS0169` above Lib/Worker.cs:7 and `#pragma warning restore CS0169` after it (one place)"),
            SuppressionScope.Of(NoWarnOf("CS0169"), [At("CS0169", "Lib/Worker.cs", 7)]));
        Assert.AreEqual((SuppressionScope.File, "`[Lib/Worker.cs]` with `dotnet_diagnostic.CA2000.severity = none` in the .editorconfig of the solution's folder (one file)"),
            SuppressionScope.Of(NoWarnOf("CA2000"), [At("CA2000", "Lib/Worker.cs", 7), At("CA2000", "Lib/Worker.cs", 19)]));
        Assert.AreEqual((SuppressionScope.Files, "an .editorconfig section for each file (Lib/A.cs, Lib/B.cs), or the shared rule set if every repository should have CA2000 lower"),
            SuppressionScope.Of(NoWarnOf("CA2000"), [At("CA2000", "Lib/B.cs", 3), At("CA2000", "Lib/A.cs", 9)]));
        // What no line of code carries belongs to the project, where NoWarn is the honest form.
        Assert.AreEqual((SuppressionScope.Project, (string?)null), SuppressionScope.Of(NoWarnOf("NU1903"), [At("NU1903", "Lib/Lib.csproj", 0)]));

        // A #pragma that nothing restores runs to the end of its file; one with its restore is one place already.
        Suppression open = new(SourceSuppressions.Pragma, "Lib/Worker.cs", 3, "CS0618", "#pragma warning disable CS0618");
        Assert.AreEqual((SuppressionScope.Place, "`#pragma warning restore CS0618` after Lib/Worker.cs:12 (one place)"),
            SuppressionScope.Of(open, [At("CS0618", "Lib/Worker.cs", 12)]));
        Assert.AreEqual((SuppressionScope.File, (string?)null), SuppressionScope.Of(open with { EndLine = 40 }, [At("CS0618", "Lib/Worker.cs", 12), At("CS0618", "Lib/Worker.cs", 30)]));

        // A rule key for one file, and Rider's inspections with their own key and comment.
        Suppression key = new(ProjectSuppressions.EditorConfig, ".editorconfig", 4, "unused_method_return_value_local", "resharper_unused_method_return_value_local_highlighting = none")
        {
            Section = "Lib/Ansi.cs"
        };
        Assert.AreEqual((SuppressionScope.Place, "`// ReSharper disable once UnusedMethodReturnValue.Local` above Lib/Ansi.cs:101 (one place)"),
            SuppressionScope.Of(key, [At("UnusedMethodReturnValue.Local", "Lib/Ansi.cs", 101, "rider")]));
        Assert.AreEqual((SuppressionScope.File, "`[Lib/Ansi.cs]` with `resharper_unused_method_return_value_local_highlighting = none` in the .editorconfig of the solution's folder (one file)"),
            SuppressionScope.Of(key with { Section = "*.cs" }, [At("UnusedMethodReturnValue.Local", "Lib/Ansi.cs", 101, "rider"), At("UnusedMethodReturnValue.Local", "Lib/Ansi.cs", 120, "rider")]));
        // A section without a slash matches the file's name in every folder, so it reaches further than one file.
        Assert.AreEqual(SuppressionScope.Files, SuppressionScope.Reach(key with { Section = "Ansi.cs" }));
        Assert.AreEqual(SuppressionScope.File, SuppressionScope.Reach(key));
        Assert.AreEqual("resharper_check_namespace_highlighting", SuppressionScope.Key("CheckNamespace", rider: true));
        Assert.AreEqual("resharper_redundant_cast_highlighting", SuppressionScope.Key("RedundantCast", rider: true));
    }

    [TestMethod]
    public void Glob_HandlesReversedRangeCaretAndCachesCompiledRegex()
    {
        var reversed = ProjectSuppressions.Glob("[z-a].cs");
        Assert.IsTrue(reversed.IsMatch("z.cs"));
        Assert.IsTrue(reversed.IsMatch("-.cs"));

        var literalCaret = ProjectSuppressions.Glob("[^a].cs");
        Assert.IsTrue(literalCaret.IsMatch("^.cs"));
        Assert.IsTrue(literalCaret.IsMatch("a.cs"));
        Assert.IsFalse(literalCaret.IsMatch("b.cs"));

        var negated = ProjectSuppressions.Glob("[!a-z].cs");
        Assert.IsTrue(negated.IsMatch("1.cs"));
        Assert.IsFalse(negated.IsMatch("m.cs"));

        Assert.AreSame(ProjectSuppressions.Glob("src/**/*.cs"), ProjectSuppressions.Glob("src/**/*.cs"));
    }

    [TestMethod]
    public void SourceSuppressions_ReadsAfterGenericAttributeAndStopsOnceBeforeComparisonBlocks()
    {
        var source = """
            using System.Diagnostics.CodeAnalysis;
            class C
            {
                [MyGeneric<int>, SuppressMessage("Usage", "CA1801")]
                void M(int value)
                {
                    switch (value)
                    {
                        // ReSharper disable once RedundantCaseLabel
                        case int n when n == 0:
                        {
                            _ = n;
                            break;
                        }
                    }
                    // ReSharper disable once InconsistentNaming
                    var x = new object[]
                    {
                        1
                    };
                }
            }
            """;
        var found = SourceSuppressions.Read("C.cs", source).Suppressions;

        var attr = Assert.ContainsSingle(found.Where(s => s.Form == SourceSuppressions.Attribute));
        Assert.AreEqual("CA1801", attr.Id);

        var switchOnce = Assert.ContainsSingle(found.Where(s => s.Id == "RedundantCaseLabel"));
        Assert.AreEqual(11, switchOnce.EndLine, "Comparison `==` at depth 0 must not prevent `{` from ending `disable once`.");

        var assignOnce = Assert.ContainsSingle(found.Where(s => s.Id == "InconsistentNaming"));
        Assert.AreEqual(20, assignOnce.EndLine, "Assignment `=` must still allow an initializer block to run through `;`.");
    }

    [TestMethod]
    public void AcceptedLines_AndKeys_HandleNonObjectElementsAndUtf8Bom()
    {
        var file = Write("eng/accepted-warnings.json", """
            {
              "accepted": [
                null,
                "ignored",
                { "code": "CS0168", "reason": "kept" }
              ]
            }
            """);
        var accepted = ProjectSuppressions.AcceptedLines(file, Path.GetDirectoryName(Path.GetDirectoryName(file))!).Single();
        Assert.AreEqual(5, accepted.Line);
        Assert.AreEqual("CS0168", accepted.Id);

        var keys = ProjectSuppressions.Keys("custom.globalconfig", "\uFEFFis_global = true\ndotnet_diagnostic.CA1822.severity = none\n");
        var key = Assert.ContainsSingle(keys);
        Assert.IsTrue(key.Global);
        Assert.AreEqual("CA1822", key.Id);
    }

    // A source generator's file lies below the build's output. Its #pragma is the generator's and no suppression of the repository.
    [TestMethod]
    public void NoWarn_ThatSilencesGeneratedCode_IsNotDead()
    {
        var root = Path.Combine(context.TestTempDirectory!, "repo");
        var generated = Path.Combine(context.TestTempDirectory!, "build", "obj", "Mapper.g.cs");
        Suppression noWarn = new(ProjectSuppressions.NoWarn, "Lib/Lib.csproj", 4, "CS1591", "<NoWarn> CS1591") { InProjectFile = true };
        Attribution attribution = new([noWarn], []);

        attribution.FromBuild(new([new(Path.Combine(root, "Lib", "Lib.csproj"), "net11.0", new HashSet<string>(StringComparer.Ordinal) { "CS1591" }, null, [generated], [],
        [
            new("CS1591", "warning", generated, 12, "Missing XML comment", null, null),
            new("CS0618", "warning", generated, 20, "Member is obsolete", "Pragma Directive", null)
        ])], []), root);

        var silenced = attribution.Silenced(noWarn);
        Assert.AreEqual(("Lib/Lib.csproj", 0), (Assert.ContainsSingle(silenced).Path, silenced[0].Line));
        Assert.AreEqual((SuppressionScope.Project, null), SuppressionScope.Of(noWarn, silenced));
        Assert.IsEmpty(attribution.Unmatched);
    }

    // The compiler is handed a .globalconfig for every folder above a project, also where there is none. An .editorconfig with
    // root = true hides the ones above it from the files below it, so not from a linked one, and no global file.
    [TestMethod]
    [DataRow("", "app/src/Lib/Code.cs", "../../.editorconfig, ../../.globalconfig")]
    [DataRow("root = true\n", "app/src/Lib/Code.cs", "../../.globalconfig")]
    [DataRow("root = true\nis_global = true\n", "app/src/Lib/Code.cs", "../../.editorconfig, ../../.globalconfig")]
    [DataRow("root = true\n", "shared/Util.cs", "../../.editorconfig, ../../.globalconfig, ../../shared/.editorconfig")]
    public void RuleFilesAboveTheSolution_AreNamed(string preamble, string compiled, string expected)
    {
        var top = Path.GetDirectoryName(Write("repo/.editorconfig", "[*.cs]\n"))!;
        var (home, src) = (Path.GetDirectoryName(top)!, Directory.CreateDirectory(Path.Combine(top, "app", "src")).FullName);
        File.WriteAllText(Path.Combine(home, ".editorconfig"), "[*.cs]\n");
        File.WriteAllText(Path.Combine(top, ".globalconfig"), "is_global = true\n");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(top, "shared")).FullName, ".editorconfig"), "[*.cs]\n");
        File.WriteAllText(Path.Combine(src, ".editorconfig"), preamble + "[*.cs]\n");
        string[] read = [.. new[] { home, top, Path.Combine(top, "shared"), src }.Select(static folder => Path.Combine(folder, ".editorconfig")),
            Path.Combine(top, ".globalconfig"), Path.Combine(top, "app", ".globalconfig")];

        var above = SuppressionsInspector.RuleFilesAbove(new([new(Path.Combine(src, "Lib", "Lib.csproj"), "net11.0", new HashSet<string>(StringComparer.Ordinal), null,
            [Path.GetFullPath(compiled, top)], read, [])], []), src, top);

        Assert.AreEqual(expected, string.Join(", ", above));
    }
}
