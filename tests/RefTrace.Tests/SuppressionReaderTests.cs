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

        // The comment's other lines: the annotation starts at its keyword and runs on.
        var refactor = Annotation.Find("Owned by the fixture.\nrefactor: the builder\nbecomes IAsyncDisposable")!.Value.Annotation!;
        Assert.AreEqual(("refactor", "the builder becomes IAsyncDisposable"), (refactor.Kind, refactor.Reason));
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
        Assert.Contains("takes no trigger", Annotation.Find("refactor until jb > 1.0: later")!.Value.Problem!);
        Assert.Contains("\"Package ~ 2\" is no trigger", Annotation.Find("unavoidable until Package ~ 2: reason")!.Value.Problem!);
        Assert.Contains("needs a reason", Annotation.Find("refactor:")!.Value.Problem!);
        Assert.Contains("does not read as", Annotation.Find("unavoidable because the upstream API is wrong")!.Value.Problem!);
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
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Some.Package" NoWarn="NU1608" />
              </ItemGroup>
            </Project>
            """);
        var root = Path.GetDirectoryName(Path.GetDirectoryName(project))!;
        var found = ProjectSuppressions.NoWarnEntries(project, root).ToArray();

        CollectionAssert.AreEqual(new[] { "nowarn RS1041 4", "nowarn CS1591 4", "nowarn CA2000 8", "nowarn CA1822 9" }, Places(found));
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
}
