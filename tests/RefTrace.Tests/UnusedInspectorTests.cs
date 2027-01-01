using System.IO.Compression;
using System.Text;
using System.Text.Json;
using RefTrace.Build;
using RefTrace.Cli;
using RefTrace.Core;
using RefTrace.Metadata;

namespace RefTrace.Tests;

// Real-SDK, offline synthetic fixture tests for `ref unused`: builds real .nupkg packages into a local temporary
// NuGet feed with an isolated globalPackagesFolder, compiles synthetic solutions with the pinned SDK, and verifies
// all four detection classes, false-positive guards, JSON schema, gate formatting, and exit codes.
[TestClass]
public sealed class UnusedInspectorTests(TestContext context)
{
    private static string _sharedFeedRoot = "";
    private static string _feedDir = "";

    [ClassInitialize]
    public static async Task BuildLocalPackageFeedAsync(TestContext classContext)
    {
        _sharedFeedRoot = PathSpelling.RealPath(Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "reftrace-unused-feed-" + Guid.NewGuid().ToString("N"))).FullName);
        _feedDir = Directory.CreateDirectory(Path.Combine(_sharedFeedRoot, "feed")).FullName;

        // Build tiny real managed DLLs once, then pack all synthetic .nupkg packages into _feedDir.
        var srcRoot = Directory.CreateDirectory(Path.Combine(_sharedFeedRoot, "pkg-src")).FullName;
        WriteFile(srcRoot, "Directory.Build.props", "<Project />");
        WriteFile(srcRoot, "Directory.Build.targets", "<Project />");
        WriteFile(srcRoot, "Directory.Packages.props", "<Project />");

        var ct = classContext.CancellationToken;
        var usedDll = await File.ReadAllBytesAsync(await CompileLibraryAsync(srcRoot, "Used.Lib", "net11.0",
            "namespace Used.Lib; public static class Helper { public static int Value() => 42; }", ct), ct);
        var deadDll = await File.ReadAllBytesAsync(await CompileLibraryAsync(srcRoot, "Dead.Lib", "net11.0",
            "namespace Dead.Lib; public static class Unused { public static int Zero() => 0; }", ct), ct);
        var umbrellaAbsDll = await File.ReadAllBytesAsync(await CompileLibraryAsync(srcRoot, "Umbrella.Pkg.Abstractions", "net11.0",
            "namespace Umbrella.Pkg.Abstractions; public interface IClient { string Name { get; } }", ct), ct);
        var umbrellaCoreDll = await File.ReadAllBytesAsync(await CompileLibraryAsync(srcRoot, "Umbrella.Pkg.Core", "net11.0",
            "namespace Umbrella.Pkg.Core; public sealed class Client { public static string Ping() => \"ok\"; }", ct), ct);
        var umbrellaTopDll = await File.ReadAllBytesAsync(await CompileLibraryAsync(srcRoot, "Umbrella.Pkg", "net11.0",
            "namespace Umbrella.Pkg; public static class Entry { public static string Version => \"1.0\"; }", ct), ct);
        var annotationsPath = await CompileLibraryAsync(srcRoot, "Fake.Annotations", "net11.0", """
            using System;
            using System.Diagnostics;
            namespace Fake.Annotations;
            [Conditional("FAKE_ANNOTATIONS")]
            [AttributeUsage(AttributeTargets.All)]
            public sealed class PublicAPIAttribute : Attribute { }
            [Conditional("FAKE_ANNOTATIONS")]
            [AttributeUsage(AttributeTargets.All)]
            public sealed class NotNullAttribute : Attribute { }
            """, ct);
        var annotationsDll = await File.ReadAllBytesAsync(annotationsPath, ct);
        var nativeDll = await File.ReadAllBytesAsync(await CompileLibraryAsync(srcRoot, "Fake.NativeBindings", "net11.0",
            "namespace Fake.NativeBindings; public static class Native { public static int Version => 1; }", ct), ct);
        var buildTransitiveDll = await File.ReadAllBytesAsync(await CompileLibraryAsync(srcRoot, "Fake.BuildTransitive", "net11.0",
            "namespace Fake.BuildTransitive; public static class Runtime { public static void Init() { } }", ct), ct);
        var pinnedDll = await File.ReadAllBytesAsync(await CompileLibraryAsync(srcRoot, "Pinned.Transitive", "net11.0",
            "namespace Pinned.Transitive; public static class Pin { public static int Level => 2; }", ct), ct);
        var oldTfmDll = await File.ReadAllBytesAsync(await CompileLibraryAsync(srcRoot, "Legacy.Helper", "net11.0",
            "namespace Legacy.Helper; public static class Old { public static int Age => 8; }", ct), ct);
        var multiTfmDll = await File.ReadAllBytesAsync(await CompileLibraryAsync(srcRoot, "MultiTfm.Lib", "net10.0",
            "namespace MultiTfm.Lib; public static class Compat { public static int Code() => 10; }", ct), ct);

        // Verify our own metadata reader detects [Conditional("FAKE_ANNOTATIONS")] on Fake.Annotations.dll.
        var annotationsMeta = AssemblyUsageInspector.TryReadPackageAssembly(annotationsPath);
        Assert.IsNotNull(annotationsMeta);
        Assert.HasCount(2, annotationsMeta.ConditionalAttributes);
        Assert.IsTrue(annotationsMeta.ConditionalAttributes.Any(a => a.ShortName == "PublicAPI" && a.Conditions.Contains("FAKE_ANNOTATIONS")));

        // Standard library packages
        WriteNupkg(_feedDir, "Used.Lib", "1.0.0",
            [("lib/net11.0/Used.Lib.dll", usedDll)],
            dependencies: [("Pinned.Transitive", "1.0.0")]);
        WriteNupkg(_feedDir, "Used.Lib.UnusedSink", "1.0.0",
            [("lib/net11.0/Used.Lib.UnusedSink.dll", deadDll)],
            dependencies: [("Used.Lib", "1.0.0")]);
        WriteNupkg(_feedDir, "Dead.Lib", "1.0.0",
            [
                ("lib/net11.0/Dead.Lib.dll", deadDll),
                // Pure NETStandardCompatError-only target must NOT mask a dead package as build-assets.
                ("buildTransitive/netstandard2.0/Dead.Lib.targets", Encoding.UTF8.GetBytes("""
                    <Project InitialTargets="NETStandardCompatError_Dead_Lib">
                      <Target Name="NETStandardCompatError_Dead_Lib">
                        <Warning Condition="false" Text="compat" />
                      </Target>
                    </Project>
                    """))
            ]);
        WriteNupkg(_feedDir, "Dead.Global", "1.0.0",
            [("lib/net11.0/Dead.Global.dll", deadDll)]);
        WriteNupkg(_feedDir, "Orphan.Cpm", "1.0.0",
            [("lib/net11.0/Orphan.Cpm.dll", deadDll)]);
        WriteNupkg(_feedDir, "Packable.Exported", "1.0.0",
            [("lib/net11.0/Packable.Exported.dll", deadDll)]);
        WriteNupkg(_feedDir, "Packable.DeadPrivate", "1.0.0",
            [("lib/net11.0/Packable.DeadPrivate.dll", deadDll)]);
        WriteNupkg(_feedDir, "Pinned.Transitive", "1.0.0",
            [("lib/net11.0/Pinned.Transitive.dll", pinnedDll)]);
        WriteNupkg(_feedDir, "Pinned.Transitive", "2.0.0",
            [("lib/net11.0/Pinned.Transitive.dll", pinnedDll)]);

        // Umbrella / fan-out family (mirrors ModelContextProtocol -> ModelContextProtocol.Core -> Microsoft.Extensions.AI.Abstractions)
        WriteNupkg(_feedDir, "Umbrella.Pkg.Abstractions", "1.0.0",
            [("lib/net11.0/Umbrella.Pkg.Abstractions.dll", umbrellaAbsDll)]);
        WriteNupkg(_feedDir, "Umbrella.Pkg.Core", "1.0.0",
            [
                ("lib/net11.0/Umbrella.Pkg.Core.dll", umbrellaCoreDll),
                ("analyzers/dotnet/cs/_._", [])
            ],
            dependencies: [("Umbrella.Pkg.Abstractions", "1.0.0")]);
        WriteNupkg(_feedDir, "Umbrella.Pkg", "1.0.0",
            [("lib/net11.0/Umbrella.Pkg.dll", umbrellaTopDll)],
            dependencies: [("Umbrella.Pkg.Core", "1.0.0")]);

        // Compile-time-stripped [Conditional] attribute package (mirrors JetBrains.Annotations)
        WriteNupkg(_feedDir, "Fake.Annotations", "1.0.0",
            [("lib/net11.0/Fake.Annotations.dll", annotationsDll)]);

        // False-positive guard packages
        WriteNupkg(_feedDir, "Fake.Analyzer", "1.0.0",
            [("analyzers/dotnet/cs/Fake.Analyzer.dll", deadDll)]);
        WriteNupkg(_feedDir, "Fake.BuildTransitive", "1.0.0",
            [
                ("lib/net11.0/Fake.BuildTransitive.dll", buildTransitiveDll),
                ("buildTransitive/Fake.BuildTransitive.targets", Encoding.UTF8.GetBytes("""
                    <Project>
                      <PropertyGroup>
                        <FakeBuildTransitiveActive>true</FakeBuildTransitiveActive>
                      </PropertyGroup>
                    </Project>
                    """))
            ]);
        WriteNupkg(_feedDir, "Fake.BuildTask", "1.0.0",
            [
                ("build/Fake.BuildTask.props", Encoding.UTF8.GetBytes("<Project><PropertyGroup><FakeTaskProp>1</FakeTaskProp></PropertyGroup></Project>")),
                ("build/Fake.BuildTask.targets", Encoding.UTF8.GetBytes("<Project><Target Name=\"FakeTaskTarget\" /></Project>"))
            ]);
        WriteNupkg(_feedDir, "Fake.NativeBindings", "1.0.0",
            [
                ("lib/net11.0/Fake.NativeBindings.dll", nativeDll),
                ("runtimes/osx-arm64/native/libfake.dylib", Encoding.UTF8.GetBytes("native")),
                ("runtimes/linux-x64/native/libfake.so", Encoding.UTF8.GetBytes("native")),
                ("runtimes/win-x64/native/fake.dll", Encoding.UTF8.GetBytes("native"))
            ]);
        WriteNupkg(_feedDir, "Fake.ContentFiles", "1.0.0",
            [("contentFiles/cs/any/FakePolyfill.cs", Encoding.UTF8.GetBytes("internal static class FakePolyfill { }\n"))]);

        // Category 4: telemetry, Fakes, OS-specific, and older-TFM transitive packages
        WriteNupkg(_feedDir, "Microsoft.ApplicationInsights", "2.23.0",
            [("lib/netstandard2.0/Microsoft.ApplicationInsights.dll", annotationsDll)]);
        WriteNupkg(_feedDir, "Microsoft.Testing.Extensions.Telemetry", "2.5.3",
            [("lib/net11.0/Microsoft.Testing.Extensions.Telemetry.dll", deadDll)],
            dependencies: [("Microsoft.ApplicationInsights", "2.23.0")]);
        WriteNupkg(_feedDir, "System.Windows.Extensions", "8.0.0",
            [
                ("lib/net8.0/System.Windows.Extensions.dll", oldTfmDll),
                ("runtimes/win/lib/net8.0/System.Windows.Extensions.dll", oldTfmDll)
            ]);
        WriteNupkg(_feedDir, "System.Security.Permissions", "8.0.0",
            [("lib/net8.0/System.Security.Permissions.dll", oldTfmDll)],
            dependencies: [("System.Windows.Extensions", "8.0.0")]);
        WriteNupkg(_feedDir, "Microsoft.QualityTools.Testing.Fakes", "18.1.1",
            [("lib/netstandard2.0/Microsoft.QualityTools.Testing.Fakes.dll", annotationsDll)],
            dependencies: [("System.Security.Permissions", "8.0.0")]);
        WriteNupkg(_feedDir, "Microsoft.Testing.Extensions.Fakes", "18.1.1",
            [("lib/netstandard2.0/Microsoft.Testing.Extensions.Fakes.dll", annotationsDll)],
            dependencies: [("Microsoft.QualityTools.Testing.Fakes", "18.1.1")]);
        WriteNupkg(_feedDir, "Legacy.Helper", "1.0.0",
            [("lib/net8.0/Legacy.Helper.dll", oldTfmDll)]);
        WriteNupkg(_feedDir, "Modern.WithLegacyDep", "1.0.0",
            [("lib/net11.0/Used.Lib.dll", usedDll)],
            dependencies: [("Legacy.Helper", "1.0.0")]);
        WriteNupkg(_feedDir, "App.WithTelemetry", "1.0.0",
            [("lib/net11.0/Used.Lib.dll", usedDll)],
            dependencies: [("Microsoft.ApplicationInsights", "2.23.0")]);
        WriteNupkg(_feedDir, "MultiTfm.Lib", "1.0.0",
            [("lib/net10.0/MultiTfm.Lib.dll", multiTfmDll)]);
    }

    [ClassCleanup]
    public static void CleanFeed()
    {
        try
        {
            if (Directory.Exists(_sharedFeedRoot)) Directory.Delete(_sharedFeedRoot, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [TestMethod]
    public async Task DirectDeadAndCpmAndGlobalPackageReference_DetectsDeadAndPreservesActivePins()
    {
        var repo = CreateWorkspace("direct-and-cpm");
        WriteFile(repo, "Directory.Packages.props", """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
              </PropertyGroup>
              <ItemGroup>
                <GlobalPackageReference Include="Fake.Analyzer" Version="1.0.0" />
                <GlobalPackageReference Include="Dead.Global" Version="1.0.0" />
                <PackageVersion Include="Used.Lib" Version="1.0.0" />
                <PackageVersion Include="Dead.Lib" Version="1.0.0" />
                <PackageVersion Include="Pinned.Transitive" Version="2.0.0" />
                <PackageVersion Include="Orphan.Cpm" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "Sample.slnx", """<Solution><Project Path="App/App.csproj" /></Solution>""");
        WriteFile(repo, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Used.Lib" />
                <PackageReference Include="Dead.Lib" />
                <PackageReference Include="Pinned.Transitive" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "App/Program.cs", """
            namespace App;
            public static class Runner { public static int Run() => Used.Lib.Helper.Value(); }
            """);

        await BuildSolutionAsync(repo, "Sample.slnx");
        var report = await UnusedInspector.RunAsync(new(Path.Combine(repo, "Sample.slnx")), IsolatedHost(repo), context.CancellationToken);

        Assert.AreEqual("fail", report.Verdict);
        // Dead.Lib (direct dead), Dead.Global (dead GlobalPackageReference), Pinned.Transitive (redundant with CPM transitive pinning), Orphan.Cpm (dead CPM version).
        var unusedPkgs = report.Findings.Where(f => f.Category == UnusedInspector.UnusedPackage).ToArray();
        Assert.IsTrue(unusedPkgs.Any(f => f.Package == "Dead.Lib" && f.Path == "App/App.csproj" && f.Line > 0));
        Assert.IsTrue(unusedPkgs.Any(f => f.Package == "Dead.Global" && f.Path == "Directory.Packages.props"
            && f.Recommendation!.Contains("<GlobalPackageReference Include=\"Dead.Global\" />", StringComparison.Ordinal)));
        Assert.IsTrue(unusedPkgs.Any(f => f.Package == "Pinned.Transitive" && f.Reason!.Contains("CentralPackageTransitivePinningEnabled", StringComparison.Ordinal)));

        var unusedCpm = report.Findings.Where(f => f.Category == UnusedInspector.UnusedCpmVersion).ToArray();
        Assert.HasCount(1, unusedCpm);
        Assert.AreEqual("Orphan.Cpm", unusedCpm[0].Package);
        Assert.AreEqual("Directory.Packages.props", unusedCpm[0].Path);
        Assert.IsGreaterThan(0, unusedCpm[0].Line);

        // Fake.Analyzer GlobalPackageReference is classified as analyzer and NOT flagged.
        Assert.IsTrue(report.Classified.Any(c => c.Package == "Fake.Analyzer" && c.Classification == "analyzer"));
        Assert.IsFalse(report.Findings.Any(f => f.Package is "Used.Lib" or "Fake.Analyzer"));

        // Removing the redundant direct <PackageReference Include="Pinned.Transitive" /> must keep <PackageVersion Include="Pinned.Transitive" /> active (NOT dead CPM!).
        WriteFile(repo, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Used.Lib" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "Directory.Packages.props", """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
              </PropertyGroup>
              <ItemGroup>
                <GlobalPackageReference Include="Fake.Analyzer" Version="1.0.0" />
                <PackageVersion Include="Used.Lib" Version="1.0.0" />
                <PackageVersion Include="Pinned.Transitive" Version="2.0.0" />
              </ItemGroup>
            </Project>
            """);
        await BuildSolutionAsync(repo, "Sample.slnx");
        var clean = await UnusedInspector.RunAsync(new(Path.Combine(repo, "Sample.slnx")), IsolatedHost(repo), context.CancellationToken);
        Assert.AreEqual("pass", clean.Verdict);
        Assert.IsEmpty(clean.Findings);
    }

    [TestMethod]
    public async Task OverScopedSharedProps_WithConditionalAttributePackage_CountsOnlyRealConsumer()
    {
        var repo = CreateWorkspace("overscoped-conditional");
        WriteFile(repo, "Sample.slnx", """
            <Solution>
              <Project Path="tests/TestA/TestA.csproj" />
              <Project Path="tests/TestB/TestB.csproj" />
              <Project Path="tests/TestC/TestC.csproj" />
            </Solution>
            """);
        WriteFile(repo, "tests/Directory.Build.props", """
            <Project>
              <Import Project="$(MSBuildThisFileDirectory)../Directory.Build.props" />
              <ItemGroup>
                <PackageReference Include="Fake.Annotations" Version="1.0.0" PrivateAssets="all" />
              </ItemGroup>
            </Project>
            """);
        foreach (var name in new[] { "TestA", "TestB", "TestC" })
        {
            WriteFile(repo, $"tests/{name}/{name}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                </Project>
                """);
        }
        // Only TestA uses [PublicAPI] from Fake.Annotations (which is stripped from IL because FAKE_ANNOTATIONS is undefined).
        WriteFile(repo, "tests/TestA/RealUse.cs", """
            using Fake.Annotations;
            namespace TestA;
            [PublicAPI]
            public sealed class RealUse { }
            """);
        // TestB has comments, strings, and System.Diagnostics.CodeAnalysis.NotNull (same short name, different namespace!).
        WriteFile(repo, "tests/TestB/FalseLooks.cs", """
            using System.Diagnostics.CodeAnalysis;
            namespace TestB;
            public sealed class FalseLooks
            {
                // [PublicAPI]
                public const string Text = "[PublicAPI]";
                public static void Guard([NotNull] object? o) { if (o is null) throw new System.ArgumentNullException(nameof(o)); }
            }
            """);
        // TestC has only an unused `using Fake.Annotations;` and no attribute application.
        WriteFile(repo, "tests/TestC/UnusedUsing.cs", """
            using Fake.Annotations;
            namespace TestC;
            public sealed class UnusedUsing { }
            """);

        await BuildSolutionAsync(repo, "Sample.slnx");
        var report = await UnusedInspector.RunAsync(new(Path.Combine(repo, "Sample.slnx")), IsolatedHost(repo), context.CancellationToken);

        Assert.AreEqual("fail", report.Verdict);
        var overScoped = report.Findings.Single(f => f.Category == UnusedInspector.OverScopedPackage);
        Assert.AreEqual("Fake.Annotations", overScoped.Package);
        Assert.AreEqual("tests/Directory.Build.props", overScoped.Path);
        Assert.AreEqual(4, overScoped.Line);
        Assert.AreEqual(1, overScoped.UsedCount);
        Assert.AreEqual(3, overScoped.TotalCount);
        Assert.HasCount(1, overScoped.UsedBy!);
        Assert.AreEqual("tests/TestA/TestA.csproj", overScoped.UsedBy![0]);
        Assert.HasCount(2, overScoped.UnusedBy!);
        Assert.Contains("tests/TestB/TestB.csproj", overScoped.UnusedBy!);
        Assert.Contains("tests/TestC/TestC.csproj", overScoped.UnusedBy!);
        Assert.IsTrue(report.Classified.Any(c => c.Project == "tests/TestA/TestA.csproj" && c.Classification == "conditional-attribute"));
    }

    [TestMethod]
    public async Task SourceFileThatCannotBeRead_IsReportedInsteadOfCallingItsPackageUnused()
    {
        var repo = CreateWorkspace("unreadable-source");
        WriteFile(repo, "src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Fake.Annotations" Version="1.0.0" PrivateAssets="all" />
                <Compile Include="../Shared/Annotated.cs" />
              </ItemGroup>
            </Project>
            """);
        // The package's only use, which the compiler strips from the assembly.
        WriteFile(repo, "src/Shared/Annotated.cs", "using Fake.Annotations; [PublicAPI] public sealed class Annotated { }");
        var project = Path.Combine(repo, "src/App/App.csproj");
        var annotated = Path.Combine(repo, "src/Shared/Annotated.cs");
        await BuildSolutionAsync(repo, "src/App/App.csproj");
        var readable = await UnusedInspector.RunAsync(new(project), IsolatedHost(repo), context.CancellationToken);
        Assert.AreEqual("conditional-attribute", readable.Classified.Single(c => c.Package == "Fake.Annotations").Classification);

        await using (new FileStream(annotated, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await AssertUnreadAsync();
        File.Delete(annotated);
        await AssertUnreadAsync();

        async Task AssertUnreadAsync()
        {
            var error = await Assert.ThrowsExactlyAsync<InspectionException>(
                () => UnusedInspector.RunAsync(new(project), IsolatedHost(repo), context.CancellationToken));
            Assert.AreEqual("unreadable-source", error.Code);
            Assert.AreEqual(PathSpelling.RealPath(annotated), error.Input);
            Assert.Contains("uses Fake.Annotations", error.Message);
            Assert.Contains("Annotated.cs", error.Message);
        }
    }

    [TestMethod]
    public async Task HelperLibraryFanOutBloat_Catches1Of3LeakingTransitivesAndRespectsPackableAndPrivateAssets()
    {
        var repo = CreateWorkspace("fanout-bloat");
        WriteFile(repo, "Sample.slnx", """
            <Solution>
              <Project Path="Shared/Shared.csproj" />
              <Project Path="PackableLib/PackableLib.csproj" />
              <Project Path="ConsumerA/ConsumerA.csproj" />
              <Project Path="ConsumerB/ConsumerB.csproj" />
              <Project Path="ConsumerC/ConsumerC.csproj" />
              <Project Path="PackUserA/PackUserA.csproj" />
              <Project Path="PackUserB/PackUserB.csproj" />
            </Solution>
            """);
        WriteFile(repo, "Shared/Shared.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <IsPackable>false</IsPackable>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Used.Lib" Version="1.0.0" />
                <PackageReference Include="Umbrella.Pkg" Version="1.0.0" />
                <PackageReference Include="Fake.Annotations" Version="1.0.0" PrivateAssets="all" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "Shared/Helpers.cs", """
            using Fake.Annotations;
            namespace Shared;
            [PublicAPI]
            public static class CommonHelper { public static int Number() => Used.Lib.Helper.Value(); }
            public static class SpecialHarness { public static string Ping() => Umbrella.Pkg.Core.Client.Ping(); }
            """);

        // Packable library with IsPackable=true: non-private dep must NOT be flagged as fan-out or dead; PrivateAssets="all" dead dep MUST be flagged.
        WriteFile(repo, "PackableLib/PackableLib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <IsPackable>true</IsPackable>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Umbrella.Pkg" Version="1.0.0" />
                <PackageReference Include="Packable.Exported" Version="1.0.0" />
                <PackageReference Include="Packable.DeadPrivate" Version="1.0.0" PrivateAssets="all" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "PackableLib/Api.cs", """
            namespace PackableLib;
            public static class PublicApi { public static string Call() => Umbrella.Pkg.Core.Client.Ping(); }
            """);

        foreach (var consumer in new[] { "ConsumerA", "ConsumerB", "ConsumerC" })
        {
            WriteFile(repo, $"{consumer}/{consumer}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../Shared/Shared.csproj" />
                  </ItemGroup>
                </Project>
                """);
        }
        // Only ConsumerA calls Shared.SpecialHarness.
        WriteFile(repo, "ConsumerA/Use.cs", """
            namespace ConsumerA;
            public static class Use
            {
                public static string Run() => Shared.CommonHelper.Number() + Shared.SpecialHarness.Ping();
            }
            """);
        WriteFile(repo, "ConsumerB/Use.cs", "namespace ConsumerB; public static class Use { public static int Run() => Shared.CommonHelper.Number(); }");
        WriteFile(repo, "ConsumerC/Use.cs", "namespace ConsumerC; public static class Use { public static int Run() => Shared.CommonHelper.Number(); }");

        // Two downstream consumers of PackableLib, only PackUserA calls PublicApi — still NOT flagged because IsPackable=true.
        foreach (var packUser in new[] { "PackUserA", "PackUserB" })
        {
            WriteFile(repo, $"{packUser}/{packUser}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../PackableLib/PackableLib.csproj" />
                  </ItemGroup>
                </Project>
                """);
        }
        WriteFile(repo, "PackUserA/Use.cs", "namespace PackUserA; public static class Use { public static string Run() => PackableLib.PublicApi.Call(); }");
        WriteFile(repo, "PackUserB/Use.cs", "namespace PackUserB; public static class Use { public static int Run() => 1; }");

        await BuildSolutionAsync(repo, "Sample.slnx");
        var report = await UnusedInspector.RunAsync(new(Path.Combine(repo, "Sample.slnx")), IsolatedHost(repo), context.CancellationToken);

        Assert.AreEqual("fail", report.Verdict);

        // Shared -> Umbrella.Pkg is caught as fan-out-bloat (1/3: ConsumerA only; leaks Umbrella.Pkg, Umbrella.Pkg.Core, Umbrella.Pkg.Abstractions).
        var fanOut = report.Findings.Where(f => f.Category == UnusedInspector.FanOutBloat).ToArray();
        Assert.HasCount(1, fanOut);
        var finding = fanOut[0];
        Assert.AreEqual("Umbrella.Pkg", finding.Package);
        Assert.AreEqual("Shared/Shared.csproj", finding.Project);
        Assert.AreEqual(1, finding.UsedCount);
        Assert.AreEqual(3, finding.TotalCount);
        Assert.Contains("Shared.SpecialHarness", finding.LibraryTypes!);
        Assert.Contains("ConsumerA/ConsumerA.csproj", finding.UsedBy!);
        Assert.Contains("ConsumerB/ConsumerB.csproj", finding.UnusedBy!);
        Assert.Contains("ConsumerC/ConsumerC.csproj", finding.UnusedBy!);
        Assert.Contains("Umbrella.Pkg/1.0.0", finding.LeakedPackages!);
        Assert.Contains("Umbrella.Pkg.Core/1.0.0", finding.LeakedPackages!);
        Assert.Contains("Umbrella.Pkg.Abstractions/1.0.0", finding.LeakedPackages!);
        Assert.IsNotNull(finding.WhyPath);
        Assert.IsNotEmpty(finding.WhyPath);

        // PackableLib -> Umbrella.Pkg is NOT flagged as fan-out (IsPackable=true).
        // PackableLib -> Packable.Exported is classified as packable-dependency (NOT unused).
        // PackableLib -> Packable.DeadPrivate (PrivateAssets="all") IS flagged as unused-package.
        Assert.IsTrue(report.Classified.Any(c => c.Package == "Packable.Exported" && c.Classification == "packable-dependency"));
        Assert.IsTrue(report.Findings.Any(f => f.Category == UnusedInspector.UnusedPackage && f.Package == "Packable.DeadPrivate"));
        Assert.IsFalse(report.Findings.Any(f => f.Package == "Used.Lib"));
    }

    [TestMethod]
    public async Task FanOutBloat_StillReportsWithUpstreamTestAboveSoleConsumer_AndSkipsWhenAnotherPathBypassesSoleConsumer()
    {
        // Case 1: ATests sits above ConsumerA and only calls ConsumerA.Use.Run(). Moving Shared.SpecialHarness
        // into ConsumerA keeps ATests working, so fan-out-bloat MUST still fire.
        var repoWithTests = CreateWorkspace("fanout-upstream-tests");
        WriteFile(repoWithTests, "Sample.slnx", """
            <Solution>
              <Project Path="Shared/Shared.csproj" />
              <Project Path="ConsumerA/ConsumerA.csproj" />
              <Project Path="ConsumerB/ConsumerB.csproj" />
              <Project Path="ATests/ATests.csproj" />
            </Solution>
            """);
        WriteFile(repoWithTests, "Shared/Shared.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><IsPackable>false</IsPackable></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Used.Lib" Version="1.0.0" />
                <PackageReference Include="Umbrella.Pkg" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repoWithTests, "Shared/Helpers.cs", """
            namespace Shared;
            public static class CommonHelper { public static int Number() => Used.Lib.Helper.Value(); }
            public static class SpecialHarness { public static string Ping() => Umbrella.Pkg.Core.Client.Ping(); }
            """);
        foreach (var consumer in new[] { "ConsumerA", "ConsumerB" })
        {
            WriteFile(repoWithTests, $"{consumer}/{consumer}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Shared/Shared.csproj" /></ItemGroup>
                </Project>
                """);
        }
        WriteFile(repoWithTests, "ConsumerA/Use.cs", "namespace ConsumerA; public static class Use { public static string Run() => Shared.SpecialHarness.Ping(); }");
        WriteFile(repoWithTests, "ConsumerB/Use.cs", "namespace ConsumerB; public static class Use { public static int Run() => Shared.CommonHelper.Number(); }");
        WriteFile(repoWithTests, "ATests/ATests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../ConsumerA/ConsumerA.csproj" /></ItemGroup>
            </Project>
            """);
        WriteFile(repoWithTests, "ATests/Tests.cs", "namespace ATests; public static class Tests { public static string Verify() => ConsumerA.Use.Run(); }");

        await BuildSolutionAsync(repoWithTests, "Sample.slnx");
        var reportWithTests = await UnusedInspector.RunAsync(new(Path.Combine(repoWithTests, "Sample.slnx")), IsolatedHost(repoWithTests), context.CancellationToken);
        Assert.AreEqual("fail", reportWithTests.Verdict);
        var fanOut = reportWithTests.Findings.Where(f => f.Category == UnusedInspector.FanOutBloat && f.Package == "Umbrella.Pkg").ToArray();
        Assert.HasCount(1, fanOut);
        Assert.IsTrue(fanOut[0].Fails);

        // Case 2: BypassApp sits above ConsumerB (not ConsumerA) and calls Shared.SpecialHarness.Ping() directly.
        // Moving SpecialHarness into ConsumerA would break BypassApp, so fan-out-bloat must be suppressed.
        var repoWithBypass = CreateWorkspace("fanout-bypass");
        WriteFile(repoWithBypass, "Sample.slnx", """
            <Solution>
              <Project Path="Shared/Shared.csproj" />
              <Project Path="ConsumerA/ConsumerA.csproj" />
              <Project Path="ConsumerB/ConsumerB.csproj" />
              <Project Path="BypassApp/BypassApp.csproj" />
            </Solution>
            """);
        WriteFile(repoWithBypass, "Shared/Shared.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><IsPackable>false</IsPackable></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Used.Lib" Version="1.0.0" />
                <PackageReference Include="Umbrella.Pkg" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repoWithBypass, "Shared/Helpers.cs", """
            namespace Shared;
            public static class CommonHelper { public static int Number() => Used.Lib.Helper.Value(); }
            public static class SpecialHarness { public static string Ping() => Umbrella.Pkg.Core.Client.Ping(); }
            """);
        foreach (var consumer in new[] { "ConsumerA", "ConsumerB" })
        {
            WriteFile(repoWithBypass, $"{consumer}/{consumer}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Shared/Shared.csproj" /></ItemGroup>
                </Project>
                """);
        }
        WriteFile(repoWithBypass, "ConsumerA/Use.cs", "namespace ConsumerA; public static class Use { public static string Run() => Shared.SpecialHarness.Ping(); }");
        WriteFile(repoWithBypass, "ConsumerB/Use.cs", "namespace ConsumerB; public static class Use { public static int Run() => Shared.CommonHelper.Number(); }");
        WriteFile(repoWithBypass, "BypassApp/BypassApp.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../ConsumerB/ConsumerB.csproj" /></ItemGroup>
            </Project>
            """);
        WriteFile(repoWithBypass, "BypassApp/App.cs", "namespace BypassApp; public static class App { public static string Run() => Shared.SpecialHarness.Ping(); }");

        await BuildSolutionAsync(repoWithBypass, "Sample.slnx");
        var reportWithBypass = await UnusedInspector.RunAsync(new(Path.Combine(repoWithBypass, "Sample.slnx")), IsolatedHost(repoWithBypass), context.CancellationToken);
        Assert.IsFalse(reportWithBypass.Findings.Any(f => f.Category == UnusedInspector.FanOutBloat && f.Package == "Umbrella.Pkg"));
    }

    [TestMethod]
    public async Task SdkProfileAndTransitiveBloat_FlagsAllMicrosoftFakesTelemetryOsSpecificAndAdvisoryOlderTfm()
    {
        var repo = CreateWorkspace("sdk-and-transitive-bloat");
        // External SDK targets file outside repoRoot simulates MSTest.Sdk injecting extensions when AllMicrosoft is set.
        var externalSdkDir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(repo)!, "fake-mstest-sdk")).FullName;
        var externalTargets = WriteFile(externalSdkDir, "ClassicEngine.targets", """
            <Project>
              <ItemGroup Condition="'$(UsingMSTestSdk)' == 'true' and '$(TestingExtensionsProfile)' == 'AllMicrosoft'">
                <PackageReference Include="Microsoft.Testing.Extensions.Fakes" Version="18.1.1" Sdk="MSTest" />
                <PackageReference Include="Microsoft.Testing.Extensions.Telemetry" Version="2.5.3" Sdk="MSTest" />
              </ItemGroup>
            </Project>
            """);

        WriteFile(repo, "Directory.Build.props", $"""
            <Project>
              <PropertyGroup>
                <UsingMSTestSdk>true</UsingMSTestSdk>
                <TestingExtensionsProfile>AllMicrosoft</TestingExtensionsProfile>
              </PropertyGroup>
              <Import Project="{externalTargets}" />
            </Project>
            """);
        WriteFile(repo, "Sample.slnx", """<Solution><Project Path="Tests/Tests.csproj" /></Solution>""");
        WriteFile(repo, "Tests/Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Modern.WithLegacyDep" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "Tests/TestCode.cs", """
            namespace Tests;
            public static class TestCode { public static int Value() => Used.Lib.Helper.Value(); }
            """);

        await BuildSolutionAsync(repo, "Sample.slnx");
        var report = await UnusedInspector.RunAsync(new(Path.Combine(repo, "Sample.slnx")), IsolatedHost(repo), context.CancellationToken);

        Assert.AreEqual("fail", report.Verdict);

        // SDK-injected packages separated cleanly.
        Assert.IsTrue(report.SdkInjected.Any(s => s.Package == "Microsoft.Testing.Extensions.Fakes"));
        Assert.IsTrue(report.SdkInjected.Any(s => s.Package == "Microsoft.Testing.Extensions.Telemetry"));

        // AllMicrosoft profile bloat detected with exact Directory.Build.props line.
        var profile = report.Findings.Single(f => f.Category == UnusedInspector.SdkProfileBloat);
        Assert.AreEqual("Directory.Build.props", profile.Path);
        Assert.AreEqual(4, profile.Line);
        Assert.Contains("Microsoft.Testing.Extensions.Fakes/18.1.1", profile.InjectedPackages!);

        // All transitive bloat kinds (Fakes, Telemetry/ApplicationInsights, OS-specific, older-TFM) are advisory;
        // AllMicrosoft (sdk-profile-bloat) still fails the verdict.
        Assert.AreEqual(0, report.Counts.TransitiveBloat);
        Assert.IsEmpty(report.Findings.Where(f => f.Category == UnusedInspector.TransitiveBloat && f.Fails));

        var advisory = report.Findings.Where(f => f.Category == UnusedInspector.TransitiveBloat && !f.Fails).ToArray();
        Assert.IsTrue(advisory.Any(f => f.Package == "Microsoft.QualityTools.Testing.Fakes" && f.BloatKind == "fakes" && f.WhyPath!.Count >= 2));
        var mtpSelf = Assert.ContainsSingle(advisory.Where(f => f.Package == "Microsoft.Testing.Extensions.Telemetry" && f.BloatKind == "telemetry"));
        Assert.Contains("<PrunePackageReference Include=\"Microsoft.Testing.Extensions.Telemetry\" Version=\"2.5.3\" />", mtpSelf.Recommendation!);
        Assert.Contains("ref check --forbid-package", mtpSelf.Recommendation!);
        var mtpAppInsights = Assert.ContainsSingle(advisory.Where(f => f.Package == "Microsoft.ApplicationInsights" && f.BloatKind == "telemetry" && f.WhyPath!.Count >= 2));
        Assert.DoesNotContain("<PrunePackageReference", mtpAppInsights.Recommendation!);
        Assert.Contains("ref check --forbid-package", mtpAppInsights.Recommendation!);
        Assert.IsTrue(advisory.Any(f => f.Package == "System.Windows.Extensions" && f.BloatKind == "os-specific" && f.AssetFramework == "net8.0" && f.WhyPath!.Count >= 3));
        Assert.IsTrue(advisory.Any(f => f.Package == "System.Security.Permissions" && f.BloatKind == "os-specific" && f.AssetFramework == "net8.0"));
        Assert.IsTrue(advisory.Any(f => f.Package == "Legacy.Helper" && f.BloatKind == "older-tfm" && f.AssetFramework == "net8.0" && f.WhyPath!.Count >= 2));
    }

    [TestMethod]
    public async Task TransitiveBloatAlone_PassesWithExitZeroAndCompactSummaryWhileJsonKeepsDetails()
    {
        var repo = CreateWorkspace("advisory-transitive-only");
        WriteFile(repo, "Sample.slnx", """<Solution><Project Path="App/App.csproj" /></Solution>""");
        WriteFile(repo, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="App.WithTelemetry" Version="1.0.0" />
                <PackageReference Include="Modern.WithLegacyDep" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "App/Program.cs", """
            namespace App;
            public static class AppMain { public static int Run() => Used.Lib.Helper.Value(); }
            """);

        await BuildSolutionAsync(repo, "Sample.slnx");
        var slnx = Path.Combine(repo, "Sample.slnx");

        var textRun = await RunCliIsolatedAsync(repo, "unused", slnx);
        Assert.AreEqual(0, textRun.Exit, textRun.Error + "\n" + textRun.Output);
        Assert.Contains("advisory transitive bloat (2): 1 older-tfm, 1 telemetry  (--json lists each package and why chain; does not fail --gate)\n", textRun.Output);
        Assert.DoesNotContain("    why:", textRun.Output);
        Assert.EndsWith("\nPASS  no dead, over-scoped, fan-out, or actionable bloated dependencies; 2 advisory transitive bloat findings\n", textRun.Output);

        var jsonRun = await RunCliIsolatedAsync(repo, "unused", slnx, "--json");
        Assert.AreEqual(0, jsonRun.Exit, jsonRun.Error + "\n" + jsonRun.Output);
        using var doc = JsonDocument.Parse(jsonRun.Output);
        var data = doc.RootElement.GetProperty("data");
        Assert.AreEqual("pass", data.GetProperty("verdict").GetString());
        Assert.AreEqual(0, data.GetProperty("counts").GetProperty("transitiveBloat").GetInt32());
        Assert.AreEqual(2, data.GetProperty("counts").GetProperty("advisoryBloat").GetInt32());
        var findings = data.GetProperty("findings").EnumerateArray().ToArray();
        Assert.HasCount(2, findings);
        var nonMtpTelemetry = Assert.ContainsSingle(findings.Where(f => f.GetProperty("package").GetString() == "Microsoft.ApplicationInsights"));
        Assert.IsFalse(nonMtpTelemetry.GetProperty("fails").GetBoolean());
        Assert.AreEqual("advisory", nonMtpTelemetry.GetProperty("severity").GetString());
        Assert.IsGreaterThanOrEqualTo(2, nonMtpTelemetry.GetProperty("whyPath").GetArrayLength());
        var recommendation = nonMtpTelemetry.GetProperty("recommendation").GetString()!;
        Assert.DoesNotContain("<PrunePackageReference", recommendation);
        Assert.Contains("ref check --forbid-package", recommendation);
    }

    [TestMethod]
    public async Task FalsePositiveGuards_CleanSolutionPassesWithZeroFailingFindings()
    {
        var repo = CreateWorkspace("false-positive-guards");
        WriteFile(repo, "Sample.slnx", """<Solution><Project Path="App/App.csproj" /></Solution>""");
        WriteFile(repo, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Used.Lib" Version="1.0.0" />
                <PackageReference Include="Fake.Analyzer" Version="1.0.0" PrivateAssets="all" />
                <PackageReference Include="Fake.BuildTransitive" Version="1.0.0" />
                <PackageReference Include="Fake.BuildTask" Version="1.0.0" PrivateAssets="all" />
                <PackageReference Include="Fake.NativeBindings" Version="1.0.0" />
                <PackageReference Include="Fake.ContentFiles" Version="1.0.0" PrivateAssets="all" />
                <PackageReference Include="Fake.Annotations" Version="1.0.0" PrivateAssets="all" />
                <!-- Non-CPM explicit transitive pin raising Pinned.Transitive from 1.0.0 to 2.0.0 -->
                <PackageReference Include="Pinned.Transitive" Version="2.0.0" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "App/Program.cs", """
            using Fake.Annotations;
            namespace App;
            [PublicAPI]
            public static class AppMain { public static int Run() => Used.Lib.Helper.Value(); }
            """);

        // Exercise CLI --build, --json, --gate, and --plain on this clean solution.
        var jsonRun = await RunCliIsolatedAsync(repo, "unused", Path.Combine(repo, "Sample.slnx"), "--build", "--json");
        Assert.AreEqual(0, jsonRun.Exit, jsonRun.Error + "\n" + jsonRun.Output);
        using var doc = JsonDocument.Parse(jsonRun.Output);
        Assert.AreEqual(2, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual("unused", doc.RootElement.GetProperty("kind").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.AreEqual("pass", data.GetProperty("verdict").GetString());
        Assert.AreEqual(0, data.GetProperty("findings").GetArrayLength());

        var classified = data.GetProperty("classified").EnumerateArray()
            .ToDictionary(el => el.GetProperty("package").GetString()!, el => el.GetProperty("classification").GetString()!, StringComparer.OrdinalIgnoreCase);
        Assert.AreEqual("analyzer", classified["Fake.Analyzer"]);
        Assert.AreEqual("build-assets", classified["Fake.BuildTransitive"]);
        Assert.AreEqual("build-assets", classified["Fake.BuildTask"]);
        Assert.AreEqual("runtime-only", classified["Fake.NativeBindings"]);
        Assert.AreEqual("content-files", classified["Fake.ContentFiles"]);
        Assert.AreEqual("conditional-attribute", classified["Fake.Annotations"]);
        Assert.AreEqual("transitive-pin", classified["Pinned.Transitive"]);

        var gateRun = await RunCliIsolatedAsync(repo, "unused", Path.Combine(repo, "Sample.slnx"), "--gate");
        Assert.AreEqual(0, gateRun.Exit);
        Assert.Contains("PASS", gateRun.Output);

        var plainRun = await RunCliIsolatedAsync(repo, "unused", Path.Combine(repo, "Sample.slnx"), "--plain");
        Assert.AreEqual(0, plainRun.Exit);
        Assert.Contains("classified non-IL packages", plainRun.Output);
    }

    [TestMethod]
    public async Task Cli_MissingRestoreOrBuild_ReturnsExit2WithStructuredErrorCode()
    {
        var repo = CreateWorkspace("missing-artifacts");
        WriteFile(repo, "Sample.slnx", """<Solution><Project Path="App/App.csproj" /></Solution>""");
        WriteFile(repo, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Used.Lib" Version="1.0.0" /></ItemGroup>
            </Project>
            """);
        WriteFile(repo, "App/Program.cs", "namespace App; public static class P { }");

        // Before restore: exit 2 with restore-required.
        var beforeRestore = await RunCliIsolatedAsync(repo, "unused", Path.Combine(repo, "Sample.slnx"), "--json");
        Assert.AreEqual(2, beforeRestore.Exit);
        using (var doc = JsonDocument.Parse(beforeRestore.Output))
        {
            Assert.AreEqual("error", doc.RootElement.GetProperty("kind").GetString());
            Assert.AreEqual("restore-required", doc.RootElement.GetProperty("data").GetProperty("code").GetString());
        }

        // After restore only (not built): exit 2 with build-required.
        var restore = await ProcessCapture.RunAsync("dotnet", ["restore", "Sample.slnx", "-v:q", "--disable-build-servers"],
            repo, TimeSpan.FromMinutes(2), context.CancellationToken, IsolatedBuildEnvironment);
        Assert.AreEqual(0, restore.ExitCode, restore.Output + "\n" + restore.Error);

        var beforeBuild = await RunCliIsolatedAsync(repo, "unused", Path.Combine(repo, "Sample.slnx"), "--json");
        Assert.AreEqual(2, beforeBuild.Exit);
        using (var doc = JsonDocument.Parse(beforeBuild.Output))
        {
            Assert.AreEqual("error", doc.RootElement.GetProperty("kind").GetString());
            Assert.AreEqual("build-required", doc.RootElement.GetProperty("data").GetProperty("code").GetString());
        }
    }

    [TestMethod]
    public async Task MultiTargetedProject_UsedOnlyOnOneFramework_IsNotFlaggedAcrossAllFrameworks()
    {
        var repo = CreateWorkspace("multi-tfm", allowAmbientSources: true);
        WriteFile(repo, "Sample.slnx", """<Solution><Project Path="Lib/Lib.csproj" /></Solution>""");
        WriteFile(repo, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>net11.0;net10.0</TargetFrameworks></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="MultiTfm.Lib" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "Lib/Code.cs", """
            namespace Lib;
            public static class Code
            {
                public static int Value() =>
            #if NET10_0
                    MultiTfm.Lib.Compat.Code();
            #else
                    11;
            #endif
            }
            """);

        await BuildSolutionAsync(repo, "Sample.slnx");
        var host = IsolatedHost(repo);
        var sln = Path.Combine(repo, "Sample.slnx");

        var allTargets = await UnusedInspector.RunAsync(new(sln), host, context.CancellationToken);
        Assert.AreEqual("pass", allTargets.Verdict);
        Assert.IsEmpty(allTargets.Findings);

        var net10Only = await UnusedInspector.RunAsync(new(sln, Framework: "net10.0"), host, context.CancellationToken);
        Assert.AreEqual("pass", net10Only.Verdict);

        var net11Only = await UnusedInspector.RunAsync(new(sln, Framework: "net11.0"), host, context.CancellationToken);
        Assert.AreEqual("fail", net11Only.Verdict);
        Assert.IsTrue(net11Only.Findings.Any(f => f.Category == UnusedInspector.UnusedPackage && f.Package == "MultiTfm.Lib"));
    }

    [TestMethod]
    public async Task DynamicLoadingCaveat_ConditionalCpmPin_AndDirectUserTelemetry_AreHandledHonestly()
    {
        var repo = CreateWorkspace("dynamic-cond-telemetry");
        WriteFile(repo, "Directory.Packages.props", """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Dead.Lib" Version="1.0.0" />
                <PackageVersion Include="Orphan.Cpm" Version="1.0.0" />
                <PackageVersion Include="Microsoft.ApplicationInsights" Version="2.23.0" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "Sample.slnx", """
            <Solution>
              <Project Path="App/App.csproj" />
              <Project Path="TelemetryApp/TelemetryApp.csproj" />
            </Solution>
            """);
        WriteFile(repo, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Dead.Lib" />
                <PackageReference Include="Orphan.Cpm" Condition="'$(Configuration)' == 'NeverBuiltConfig'" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "App/Loader.cs", """
            using System.Reflection;
            namespace App;
            public static class Loader
            {
                public static Assembly LoadPlugin() => Assembly.Load("Dead.Lib");
            }
            """);
        WriteFile(repo, "TelemetryApp/TelemetryApp.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.ApplicationInsights" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "TelemetryApp/Tracker.cs", """
            using System;
            namespace TelemetryApp;
            public static class Tracker
            {
                public static Type Marker() => typeof(Fake.Annotations.PublicAPIAttribute);
            }
            """);

        await BuildSolutionAsync(repo, "Sample.slnx");
        var report = await UnusedInspector.RunAsync(new(Path.Combine(repo, "Sample.slnx")), IsolatedHost(repo), context.CancellationToken);

        Assert.AreEqual("fail", report.Verdict);

        // 1. Unused package in an assembly calling Assembly.Load surfaces a DynamicLoadingNote caveat.
        var deadFinding = report.Findings.Single(f => f.Category == UnusedInspector.UnusedPackage && f.Package == "Dead.Lib");
        Assert.IsNotNull(deadFinding.DynamicLoadingNote);
        Assert.Contains("System.Reflection.Assembly.Load", deadFinding.DynamicLoadingNote, StringComparison.Ordinal);

        // 2. Conditioned <PackageReference> in an evaluated project keeps its CPM <PackageVersion> from false-positive dead flagging.
        Assert.IsFalse(report.Findings.Any(f => f.Category == UnusedInspector.UnusedCpmVersion && f.Package == "Orphan.Cpm"));
        Assert.IsTrue(report.Notes.Any(n => n.Contains("Orphan.Cpm", StringComparison.Ordinal) && n.Contains("conditionally", StringComparison.Ordinal)));

        // 3. User-declared, actively used Microsoft.ApplicationInsights is NOT flagged as transitive-bloat.
        Assert.IsFalse(report.Findings.Any(f => f.Package == "Microsoft.ApplicationInsights"));
    }

    [TestMethod]
    public async Task UnusedSatellitePackageAndExcludedBuildAssets_AreFlaggedAsUnused()
    {
        var repo = CreateWorkspace("satellite-and-exclude-build");
        WriteFile(repo, "Sample.slnx", """<Solution><Project Path="App/App.csproj" /></Solution>""");
        WriteFile(repo, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Used.Lib" Version="1.0.0" />
                <PackageReference Include="Used.Lib.UnusedSink" Version="1.0.0" />
                <PackageReference Include="Fake.BuildTask" Version="1.0.0" ExcludeAssets="build" />
                <PackageReference Include="Fake.BuildTransitive" Version="1.0.0" ExcludeAssets="build" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "App/Program.cs", """
            namespace App;
            public static class Runner { public static int Run() => Used.Lib.Helper.Value(); }
            """);

        await BuildSolutionAsync(repo, "Sample.slnx");
        var report = await UnusedInspector.RunAsync(new(Path.Combine(repo, "Sample.slnx")), IsolatedHost(repo), context.CancellationToken);

        Assert.AreEqual("fail", report.Verdict);
        var unused = report.Findings.Where(f => f.Category == UnusedInspector.UnusedPackage).Select(f => f.Package).ToArray();
        Assert.Contains("Used.Lib.UnusedSink", unused);
        Assert.Contains("Fake.BuildTask", unused);
        Assert.DoesNotContain("Used.Lib", unused);
        Assert.DoesNotContain("Fake.BuildTransitive", unused);
        Assert.IsTrue(report.Classified.Any(c => c.Package == "Fake.BuildTransitive" && c.Classification == "build-assets"));
    }

    [TestMethod]
    public async Task FrameworkFilter_DoesNotFlagActiveCpmTransitivePinFromAnotherTargetFramework()
    {
        var repo = CreateWorkspace("cpm-transitive-filter", allowAmbientSources: true);
        WriteFile(repo, "Directory.Packages.props", """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Used.Lib" Version="1.0.0" />
                <PackageVersion Include="MultiTfm.Lib" Version="1.0.0" />
                <PackageVersion Include="Pinned.Transitive" Version="2.0.0" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "Sample.slnx", """<Solution><Project Path="Lib/Lib.csproj" /></Solution>""");
        WriteFile(repo, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>net11.0;net10.0</TargetFrameworks></PropertyGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net11.0'">
                <PackageReference Include="Used.Lib" />
              </ItemGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <PackageReference Include="MultiTfm.Lib" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(repo, "Lib/Code.cs", """
            namespace Lib;
            public static class Code
            {
                public static int Value() =>
            #if NET10_0
                    MultiTfm.Lib.Compat.Code();
            #else
                    Used.Lib.Helper.Value();
            #endif
            }
            """);

        await BuildSolutionAsync(repo, "Sample.slnx");
        var report = await UnusedInspector.RunAsync(
            new(Path.Combine(repo, "Sample.slnx"), Framework: "net10.0"),
            IsolatedHost(repo),
            context.CancellationToken);

        Assert.IsFalse(report.Findings.Any(f => f.Category == UnusedInspector.UnusedCpmVersion && f.Package == "Pinned.Transitive"),
            $"Active CPM transitive pin on net11.0 must not be flagged as unused-cpm-version when filtering to net10.0. Findings: {string.Join("; ", report.Findings.Select(f => f.Summary))}");
    }

    private string CreateWorkspace(string name, bool allowAmbientSources = false)
    {
        var outer = PathSpelling.RealPath(Directory.CreateDirectory(
            Path.Combine(context.TestTempDirectory!, $"unused-{name}-{Guid.NewGuid():N}")).FullName);
        var repo = Directory.CreateDirectory(Path.Combine(outer, "repo")).FullName;
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var globalPackages = Path.Combine(outer, "packages");
        var clear = allowAmbientSources ? "" : "<clear />\n                ";
        WriteFile(repo, "NuGet.config", $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <config>
                <add key="globalPackagesFolder" value="{globalPackages}" />
              </config>
              <packageSources>
                {clear}<add key="local" value="{_feedDir}" />
              </packageSources>
            </configuration>
            """);
        WriteFile(repo, "Directory.Build.props", "<Project />");
        WriteFile(repo, "Directory.Build.targets", "<Project />");
        WriteFile(repo, "Directory.Packages.props", "<Project />");
        return repo;
    }

    // Disable persistent MSBuild/VBCSCompiler servers on synthetic test workspaces so worker processes never stay
    // behind locking temporary folders or carrying test analyzers into later CI steps on Windows.
    private static readonly Dictionary<string, string?> IsolatedBuildEnvironment = new(StringComparer.Ordinal)
    {
        ["MSBUILDDISABLENODEREUSE"] = "1",
        ["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1"
    };

    private static MachineHost IsolatedHost(string currentDirectory) => new()
    {
        CurrentDirectory = currentDirectory,
        Run = RunIsolatedAsync
    };

    private static Task<ProcessResult> RunIsolatedAsync(ProcessRequest request, CancellationToken token)
    {
        Dictionary<string, string?> environment = new(request.Environment, StringComparer.Ordinal)
        {
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1"
        };
        var arguments = request.Arguments;
        if (string.Equals(request.Executable, "dotnet", StringComparison.OrdinalIgnoreCase)
            && arguments.Count > 0 && arguments[0] is "build" or "restore")
        {
            arguments = [.. arguments, "--disable-build-servers", "-p:UseSharedCompilation=false"];
        }
        return ProcessCapture.RunAsync(request.Executable, arguments, request.Directory, request.Timeout, token, environment);
    }

    private async Task<(int Exit, string Output, string Error)> RunCliIsolatedAsync(string repo, params string[] arguments)
    {
        await using var output = new StringWriter();
        await using var error = new StringWriter();
        var exit = await CliApplication.RunAsync(arguments, output, error, packageSource: null, context.CancellationToken, IsolatedHost(repo));
        return (exit, output.ToString(), error.ToString());
    }

    private async Task BuildSolutionAsync(string repo, string solution)
    {
        var result = await ProcessCapture.RunAsync("dotnet",
            ["build", solution, "-nologo", "-v:q", "--disable-build-servers", "-p:UseSharedCompilation=false"],
            repo, TimeSpan.FromMinutes(3), context.CancellationToken, IsolatedBuildEnvironment);
        Assert.AreEqual(0, result.ExitCode, $"Fixture build failed:\n{result.Output}\n{result.Error}");
    }

    private static async Task<string> CompileLibraryAsync(string root, string name, string tfm, string code, CancellationToken token)
    {
        var dir = Path.Combine(root, name);
        WriteFile(dir, $"{name}.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>{tfm}</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>disable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        WriteFile(dir, "Code.cs", code);
        var build = await ProcessCapture.RunAsync("dotnet",
            ["build", $"{name}.csproj", "-c", "Release", "-nologo", "-v:q", "--disable-build-servers", "-p:UseSharedCompilation=false"],
            dir, TimeSpan.FromMinutes(2), token, IsolatedBuildEnvironment);
        Assert.AreEqual(0, build.ExitCode, $"Failed compiling fixture package DLL {name}:\n{build.Output}\n{build.Error}");
        var dll = Path.Combine(dir, "bin", "Release", tfm, $"{name}.dll");
        Assert.IsTrue(File.Exists(dll), $"Missing compiled DLL at {dll}");
        return dll;
    }

    private static void WriteNupkg(
        string feedDir,
        string id,
        string version,
        IReadOnlyList<(string Path, byte[] Bytes)> files,
        IReadOnlyList<(string Id, string Version)>? dependencies = null)
    {
        var nupkgPath = Path.Combine(feedDir, $"{id}.{version}.nupkg");
        using var archive = ZipFile.Open(nupkgPath, ZipArchiveMode.Create);
        var depsXml = dependencies is not { Count: > 0 }
            ? ""
            : "<dependencies><group>" + string.Join("", dependencies.Select(d => $"<dependency id=\"{d.Id}\" version=\"{d.Version}\" />")) + "</group></dependencies>";
        var contentFilesXml = files.Any(f => f.Path.StartsWith("contentFiles/", StringComparison.OrdinalIgnoreCase))
            ? "<contentFiles><files include=\"cs/any/*.cs\" buildAction=\"Compile\" /></contentFiles>"
            : "";
        var nuspec = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
              <metadata>
                <id>{id}</id>
                <version>{version}</version>
                <authors>RefTrace Tests</authors>
                <description>Synthetic fixture package {id}.</description>
                {depsXml}
                {contentFilesXml}
              </metadata>
            </package>
            """;
        var nuspecEntry = archive.CreateEntry($"{id}.nuspec");
        using (var writer = new StreamWriter(nuspecEntry.Open(), new UTF8Encoding(false)))
            writer.Write(nuspec);

        foreach (var (path, bytes) in files)
        {
            var entry = archive.CreateEntry(path);
            using var stream = entry.Open();
            stream.Write(bytes);
        }
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }
}
