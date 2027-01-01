using System.Collections.Immutable;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using RefTrace.Cli;
using RefTrace.Core;

namespace RefTrace.Tests;

[TestClass]
public sealed class PackageApiTests(TestContext context)
{
    internal const string Source = "https://feed.example/v3/index.json";
    private const string Registration = "https://feed.example/registration/";

    private static readonly byte[] Fixture = File.ReadAllBytes(LanguageMetadataTests.FixturePath());
    private static readonly byte[] Model = File.ReadAllBytes(typeof(ApiType).Assembly.Location);

    // A package source held in memory: URL to status and body.
    internal sealed class MemorySource : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, byte[] Body)> _answers = new(StringComparer.Ordinal);
        public List<string> Requests { get; } = [];

        public MemorySource Add(string url, string body) => Add(url, Encoding.UTF8.GetBytes(body));
        public MemorySource Add(string url, byte[] body, HttpStatusCode status = HttpStatusCode.OK)
        {
            _answers[url] = (status, body);
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (Requests) Requests.Add(url);
            return Task.FromResult(_answers.TryGetValue(url, out var answer)
                ? new HttpResponseMessage(answer.Status) { Content = new ByteArrayContent(answer.Body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static byte[] Package(string id, string version, params (string Path, byte[] Bytes)[] files)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, id + ".nuspec", Encoding.UTF8.GetBytes(
                $"""<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>{id}</id><version>{version}</version></metadata></package>"""));
            foreach (var (path, bytes) in files) Write(archive, path, bytes);
        }
        return buffer.ToArray();

        static void Write(ZipArchive archive, string path, byte[] bytes)
        {
            using var stream = archive.CreateEntry(path).Open();
            stream.Write(bytes);
        }
    }

    private static string Leaf(string version, string published, bool? listed = null)
        => $$"""{"catalogEntry":{"version":"{{version}}","published":"{{published}}"{{(listed is null ? "" : ",\"listed\":" + (listed.Value ? "true" : "false"))}}},"packageContent":"https://feed.example/demo.{{version}}.nupkg"}""";

    // 1.0.0 sits on a page of its own that the registration only links; 2.1.0 is unlisted; 3.0.0-rc.1 is a prerelease.
    internal static MemorySource DemoSource()
    {
        var source = new MemorySource()
            .Add(Source, $$"""{"resources":[{"@type":["Ignored"],"@id":"https://feed.example/ignored/"},{"@type":"RegistrationsBaseUrl/3.6.0","@id":"{{Registration}}"}]}""")
            .Add(Registration + "demo/index.json", $$"""
                {"items":[
                  {"@id":"{{Registration}}demo/page1.json"},
                  {"items":[{{Leaf("2.0.0", "2026-03-04T05:06:07.890+01:00", listed: true)}},{{Leaf("2.1.0", "1900-01-01T00:00:00+00:00", listed: false)}},{{Leaf("3.0.0-rc.1", "2026-05-01T00:00:00Z")}}]}
                ]}
                """)
            .Add(Registration + "demo/page1.json", $$"""{"items":[{{Leaf("1.0.0", "2025-01-02T03:04:05Z")}}]}""");
        foreach (var version in new[] { "1.0.0", "2.0.0", "2.1.0", "3.0.0-rc.1" })
            source.Add($"https://feed.example/demo.{version}.nupkg", Package("Demo", version, ("lib/net10.0/Demo.dll", version == "1.0.0" ? Model : Fixture)));
        return source;
    }

    private async Task<(int Exit, string Output, string Error)> RunAsync(HttpMessageHandler? source, params string[] arguments)
    {
        await using var output = new StringWriter();
        await using var error = new StringWriter();
        var exit = await CliApplication.RunAsync(arguments, output, error, source, context.CancellationToken);
        return (exit, output.ToString(), error.ToString());
    }

    private string Save(string name, byte[] package)
    {
        var path = Path.Combine(context.TestTempDirectory!, name);
        File.WriteAllBytes(path, package);
        return path;
    }

    private static JsonElement Data(string output, string kind)
    {
        using var document = JsonDocument.Parse(output);
        Assert.AreEqual(2, document.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual(kind, document.RootElement.GetProperty("kind").GetString());
        return document.RootElement.GetProperty("data").Clone();
    }

    [TestMethod]
    public async Task Api_WithoutVersion_TakesTheNewestListedStableRelease()
    {
        using var source = DemoSource();
        var result = await RunAsync(source, "api", "Demo", "--source", Source, "--json");
        Assert.AreEqual(0, result.Exit, result.Output);
        var package = Data(result.Output, "api").GetProperty("package");
        Assert.AreEqual("2.0.0", package.GetProperty("version").GetString());
        Assert.AreEqual("2026-03-04T04:06:07Z", package.GetProperty("published").GetString());
        Assert.IsTrue(package.GetProperty("listed").GetBoolean());
        Assert.AreEqual("https://feed.example/demo.2.0.0.nupkg", package.GetProperty("source").GetString());
        Assert.AreEqual("net10.0", package.GetProperty("framework").GetString());
        Assert.HasCount(64, package.GetProperty("sha256").GetString()!);
        // The linked page is fetched, and only the selected version is downloaded.
        CollectionAssert.Contains(source.Requests, Registration + "demo/page1.json");
        Assert.AreEqual(1, source.Requests.Count(url => url.EndsWith(".nupkg", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Api_PrereleaseAndExplicitVersion_ReachWhatTheDefaultSkips()
    {
        using var source = DemoSource();
        var prerelease = await RunAsync(source, "api", "demo", "--prerelease", "--source", Source, "--json");
        Assert.AreEqual("3.0.0-rc.1", Data(prerelease.Output, "api").GetProperty("package").GetProperty("version").GetString());

        var unlisted = await RunAsync(source, "api", "Demo", "2.1.0", "--source", Source);
        Assert.AreEqual(0, unlisted.Exit, unlisted.Error);
        Assert.StartsWith("# Demo 2.1.0\n\n- Package: Demo 2.1.0, published 1900-01-01T00:00:00Z, unlisted, framework folder net10.0, SHA-256 ", unlisted.Output);
    }

    [TestMethod]
    public async Task Api_UnknownVersionPackageAndSource_AreTypedErrors()
    {
        using var source = DemoSource();
        var version = await RunAsync(source, "api", "Demo", "9.9.9", "--source", Source, "--json");
        Assert.AreEqual(2, version.Exit);
        var error = Data(version.Output, "error");
        Assert.AreEqual("version-not-found", error.GetProperty("code").GetString());
        // Unlisted 2.1.0 is no candidate.
        CollectionAssert.AreEqual(new[] { "3.0.0-rc.1", "2.0.0", "1.0.0" },
            error.GetProperty("candidates").EnumerateArray().Select(item => item.GetString()).ToArray());

        var package = await RunAsync(source, "api", "Absent", "--source", Source, "--json");
        Assert.AreEqual("package-not-found", Data(package.Output, "error").GetProperty("code").GetString());

        using var failing = new MemorySource();
        var broken = await RunAsync(failing.Add(Source, [], HttpStatusCode.InternalServerError), "api", "Demo", "--source", Source, "--json");
        Assert.AreEqual("feed-unavailable", Data(broken.Output, "error").GetProperty("code").GetString());

        var insecure = await RunAsync(source, "api", "Demo", "--source", "http://feed.example/v3/index.json", "--json");
        Assert.AreEqual("invalid-argument", Data(insecure.Output, "error").GetProperty("code").GetString());

        using var noStable = new MemorySource();
        noStable.Add(Source, $$"""{"resources":[{"@type":"RegistrationsBaseUrl","@id":"{{Registration}}"}]}""")
            .Add(Registration + "demo/index.json", $$"""{"items":[{"items":[{{Leaf("1.0.0-beta.1", "2026-01-01T00:00:00Z")}}]}]}""");
        var stable = await RunAsync(noStable, "api", "Demo", "--source", Source, "--json");
        Assert.AreEqual("version-not-found", Data(stable.Output, "error").GetProperty("code").GetString());
    }

    [TestMethod]
    public void Archive_SelectsTheNewestNeutralFrameworkAndPrefersReferenceAssemblies()
    {
        var package = Package("Demo", "1.0.0",
            ("lib/netstandard2.0/Demo.dll", Fixture), ("lib/net462/Demo.dll", Fixture),
            ("lib/net8.0/Demo.dll", Fixture), ("lib/net10.0/Demo.dll", Fixture), ("lib/net10.0/Extra.dll", Model),
            ("ref/net10.0/Demo.dll", Fixture), ("lib/net11.0-windows10.0.19041/Demo.dll", Fixture),
            ("lib/net10.0/de/Demo.resources.dll", Fixture), ("runtimes/win-x64/native/demo.dll", [1, 2, 3]), ("lib/net10.0/_._", []));

        var contents = PackageArchive.Read(package, "demo.nupkg");
        Assert.AreEqual("Demo", contents.Id);
        Assert.AreEqual("1.0.0", contents.Version);
        Assert.AreEqual("net10.0", contents.Framework);
        CollectionAssert.AreEqual(new[] { "net10.0", "net8.0", "netstandard2.0", "net462", "net11.0-windows10.0.19041" }, contents.Frameworks.ToArray());
        CollectionAssert.AreEqual(new[] { "lib/net10.0/Extra.dll", "ref/net10.0/Demo.dll" }, contents.Assemblies.Select(entry => entry.Path).ToArray());

        Assert.AreEqual("netstandard2.0", PackageArchive.Read(package, "demo.nupkg", "NetStandard2.0").Framework);
        var missing = Assert.ThrowsExactly<InspectionException>(() => PackageArchive.Read(package, "demo.nupkg", "net6.0"));
        Assert.AreEqual("target-not-found", missing.Code);
        Assert.HasCount(5, missing.Candidates!);
    }

    [TestMethod]
    public void Archive_IncludesAssembliesThatTheBuildFilesReference()
    {
        const string references = """
            <Project>
              <PropertyGroup><Root>$(MSBuildThisFileDirectory)</Root></PropertyGroup>
              <ItemGroup>
                <Reference Include="Extra"><HintPath>$(Root)Extra.dll</HintPath></Reference>
                <Reference Include="Demo"><HintPath>$(MSBuildThisFileDirectory)Demo.dll</HintPath></Reference>
                <Reference Include="Absent"><HintPath>$(Root)Absent.dll</HintPath></Reference>
              </ItemGroup>
              <UsingTask TaskName="Pack" AssemblyFile="$(MSBuildThisFileDirectory)Tasks.dll" />
            </Project>
            """;
        var package = Package("Demo", "1.0.0",
            ("lib/net10.0/Demo.dll", Fixture), ("lib/netstandard2.0/Demo.dll", Fixture),
            ("buildTransitive/net10.0/Demo.targets", Encoding.UTF8.GetBytes(references)),
            ("buildTransitive/net10.0/Extra.dll", Model), ("buildTransitive/net10.0/Demo.dll", Model),
            ("buildTransitive/net10.0/Tasks.dll", Model), ("buildTransitive/net10.0/winui/Extra.dll", Model),
            ("build/net10.0/Broken.props", "<Project"u8.ToArray()));

        var contents = PackageArchive.Read(package, "demo.nupkg");
        // The lib copy of Demo.dll wins, the task assembly and the platform subfolder stay out.
        CollectionAssert.AreEqual(new[] { "buildTransitive/net10.0/Extra.dll", "lib/net10.0/Demo.dll" },
            contents.Assemblies.Select(entry => entry.Path).ToArray());
        Assert.AreEqual("buildTransitive/net10.0/Demo.targets", contents.Assemblies[0].ReferencedBy);
        Assert.IsNull(contents.Assemblies[1].ReferencedBy);
        // Another framework folder has no build files of its own.
        Assert.HasCount(1, PackageArchive.Read(package, "demo.nupkg", "netstandard2.0").Assemblies);
    }

    [TestMethod]
    public void Archive_WithoutAssembliesOrZipStructure_IsRejected()
    {
        var tools = Assert.ThrowsExactly<InspectionException>(() =>
            PackageArchive.Read(Package("Demo", "1.0.0", ("tools/net10.0/any/Demo.dll", Fixture)), "demo.nupkg"));
        Assert.AreEqual("unsupported-artifact", tools.Code);
        var text = Assert.ThrowsExactly<InspectionException>(() => PackageArchive.Read("not a zip"u8.ToArray(), "demo.nupkg"));
        Assert.AreEqual("invalid-artifact", text.Code);
    }

    [TestMethod]
    public void Archive_WithCaseCollidingZipEntries_DoesNotThrowArgumentException()
    {
        var package = Package("Demo", "1.0.0",
            ("lib/net10.0/Demo.dll", Fixture),
            ("buildTransitive/net10.0/Demo.targets", "<Project><ItemGroup><Reference Include=\"Extra\"><HintPath>$(MSBuildThisFileDirectory)Extra.dll</HintPath></Reference></ItemGroup></Project>"u8.ToArray()),
            ("buildTransitive/net10.0/Extra.dll", Model),
            ("buildTransitive/net10.0/extra.dll", Model));

        var contents = PackageArchive.Read(package, "demo.nupkg");
        Assert.IsTrue(contents.Assemblies.Any(a => a.Path.EndsWith("Demo.dll", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public void PackageArchive_RejectsEntryLargerThan256MiB()
    {
        using var stream = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            var nuspec = archive.CreateEntry("Demo.nuspec");
            using (var w = new StreamWriter(nuspec.Open()))
                w.Write("<package><metadata><id>Demo</id><version>1.0.0</version></metadata></package>");

            var huge = archive.CreateEntry("lib/net11.0/Huge.dll", System.IO.Compression.CompressionLevel.Fastest);
            using var entryStream = huge.Open();
            var zeros = new byte[1024 * 1024];
            for (var i = 0; i < 257; i++)
                entryStream.Write(zeros, 0, zeros.Length);
        }

        var zipBytes = stream.ToArray();
        var declaredError = Assert.ThrowsExactly<InspectionException>(() => PackageArchive.Read(zipBytes, "huge.nupkg"));
        Assert.AreEqual("invalid-artifact", declaredError.Code);
        Assert.Contains("oversized length", declaredError.Message);

        // Spoof the ZIP uncompressed-size header fields ONLY in the local file header and central directory header
        // for Huge.dll (never touching the deflate payload) from 257 MiB down to 1024 bytes so the header length
        // check passes; .NET's CrcValidatingReadStream rejects the archive as invalid-artifact before reading 256 MiB.
        var spoofed = (byte[])zipBytes.Clone();
        const uint declaredBytes = 257u * 1024u * 1024u;
        const uint claimedBytes = 1024u;
        var patched = 0;
        for (var i = 0; i + 46 <= spoofed.Length; i++)
        {
            var sig = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(spoofed.AsSpan(i, 4));
            if (sig == 0x04034b50u && System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(spoofed.AsSpan(i + 22, 4)) == declaredBytes)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(spoofed.AsSpan(i + 22, 4), claimedBytes);
                patched++;
            }
            else if (sig == 0x02014b50u && System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(spoofed.AsSpan(i + 24, 4)) == declaredBytes)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(spoofed.AsSpan(i + 24, 4), claimedBytes);
                patched++;
            }
        }
        Assert.AreEqual(2, patched, "Expected uncompressed size in both local and central directory headers.");

        var spoofedError = Assert.ThrowsExactly<InspectionException>(() => PackageArchive.Read(spoofed, "spoofed.nupkg"));
        Assert.AreEqual("invalid-artifact", spoofedError.Code);

        // Directly exercise the streaming byte-cap and negative-length guards in ReadBounded
        // (which the old stream.CopyTo(new MemoryStream((int)entry.Length)) failed to protect against).
        using var oversizedStream = new MemoryStream(new byte[5000]);
        var streamError = Assert.ThrowsExactly<InspectionException>(() =>
            PackageArchive.ReadBounded(oversizedStream, declaredLength: 1024, maxBytes: 4096, "lib/net11.0/Bomb.dll", "bomb.nupkg"));
        Assert.AreEqual("invalid-artifact", streamError.Code);
        Assert.Contains("is larger than 256 MiB", streamError.Message);

        using var emptyStream = new MemoryStream();
        var negativeError = Assert.ThrowsExactly<InspectionException>(() =>
            PackageArchive.ReadBounded(emptyStream, declaredLength: -1, maxBytes: 4096, "lib/net11.0/Neg.dll", "neg.nupkg"));
        Assert.AreEqual("invalid-artifact", negativeError.Code);
        Assert.Contains("invalid or oversized length", negativeError.Message);
    }

    [TestMethod]
    public async Task Api_Markdown_IsOneDeclarationPerLineAndTheSameOnEveryRun()
    {
        var path = Save("Demo.1.0.0.nupkg", Package("Demo", "1.0.0", ("lib/net11.0/RefTrace.LanguageFixture.dll", Fixture), ("lib/net11.0/native.dll", [1, 2, 3])));
        var first = await RunAsync(null, "api", path);
        var second = await RunAsync(null, "api", path, "--plain");
        Assert.AreEqual(0, first.Exit, first.Error);
        Assert.AreEqual(first.Output, second.Output);
        Assert.DoesNotContain("\r", first.Output);
        Assert.EndsWith("```\n", first.Output);

        var lines = first.Output.Split('\n');
        Assert.AreEqual("# Demo 1.0.0", lines[0]);
        Assert.Contains("## lib/net11.0/RefTrace.LanguageFixture.dll", lines);
        // A generic type's backtick is escaped in the heading and kept in the declaration.
        var heading = Array.IndexOf(lines, "### RefTrace.LanguageFixture.Outcomes\\`1+Result\\`1");
        Assert.IsGreaterThan(0, heading);
        CollectionAssert.AreEqual(new[] { "", "```text" }, lines[(heading + 1)..(heading + 3)]);
        Assert.StartsWith("sealed class RefTrace.LanguageFixture.Outcomes`1+Result`1<TOuter, TInner> : ", lines[heading + 3]);
        // Stability markers stand in front of the declaration and of every member the type contains.
        Assert.Contains("[experimental FIX001] sealed class RefTrace.LanguageFixture.Preview", lines);
        Assert.Contains("[experimental FIX001] public static System.Void Member()", lines);
        Assert.Contains("[obsolete: Use Current instead.] public System.Void Old()", lines);
        // Types appear in ordinal order.
        var types = lines.Where(line => line.StartsWith("### ", StringComparison.Ordinal)).ToArray();
        CollectionAssert.AreEqual(types.Order(StringComparer.Ordinal).ToArray(), types);

        var filtered = await RunAsync(null, "api", path, "--type", "*.Approved", "--json");
        var assembly = Data(filtered.Output, "api").GetProperty("assemblies")[0];
        Assert.AreEqual("RefTrace.LanguageFixture.Approved", assembly.GetProperty("types").EnumerateArray().Single().GetProperty("name").GetString());
        Assert.AreEqual(filtered.Output, (await RunAsync(null, "api", path, "--type", "Approved", "--json")).Output);

        var typo = await RunAsync(null, "api", path, "--type", "approved");
        Assert.AreEqual(2, typo.Exit);
        Assert.Contains("No public type matches --type 'approved'.", typo.Error);
    }

    // Azure.Identity 1.21 has no type of its own left: all 55 are forwarded to Azure.Core, and code that uses them compiles.
    [TestMethod]
    public void Compare_TypeThatTheNewerAssemblyForwards_IsMovedAndNotRemoved()
    {
        var before = new PackageAssembly("lib/net10.0/A.dll", new("A", "1.0.0.0", null, null), null, null, false, [Type("N.T", null, "public System.Void M()"), Type("N.Gone", null, "public System.Void M()")]);
        var after = before with { Types = [], Forwards = [new("N.T", "B")] };

        var changes = ApiComparison.Compare([before], [after]).Select(change => (change.Name, change.Change, change.MovedTo, change.Removed.Length));

        Assert.AreSequenceEqual([("N.Gone", "removed", null, 1), ("N.T", "moved", "B", 0)], changes);
    }

    [TestMethod]
    public async Task Api_Since_ReportsAddedAndRemovedTypesBetweenTwoPackages()
    {
        var older = Save("Demo.1.0.0.nupkg", Package("Demo", "1.0.0", ("lib/net11.0/Demo.dll", Model)));
        var newer = Save("Demo.2.0.0.nupkg", Package("Demo", "2.0.0", ("lib/net11.0/Demo.dll", Fixture)));

        var json = await RunAsync(null, "api", newer, "--since", older, "--json");
        Assert.AreEqual(0, json.Exit, json.Output);
        var data = Data(json.Output, "api-changes");
        Assert.AreEqual("1.0.0", data.GetProperty("before").GetProperty("version").GetString());
        Assert.AreEqual("2.0.0", data.GetProperty("after").GetProperty("version").GetString());
        var changes = data.GetProperty("types").EnumerateArray().ToLookup(type => type.GetProperty("change").GetString());
        Assert.IsTrue(changes["removed"].Any(type => type.GetProperty("name").GetString() == "RefTrace.Core.ApiType"));
        Assert.IsTrue(changes["added"].Any(type => type.GetProperty("name").GetString() == "RefTrace.LanguageFixture.Approved"));
        Assert.IsFalse(changes["changed"].Any());

        var text = await RunAsync(null, "api", newer, "--since", older);
        Assert.StartsWith("# Demo 1.0.0 to 2.0.0\n", text.Output);
        Assert.Contains("\n## Added types\n", text.Output);
        Assert.Contains("\n```diff\n+ sealed class RefTrace.LanguageFixture.Approved\n", text.Output);
        Assert.Contains("\n## Removed types\n", text.Output);
        // What can break a caller stands before what is new.
        Assert.IsLessThan(text.Output.IndexOf("## Added types", StringComparison.Ordinal), text.Output.IndexOf("## Removed types", StringComparison.Ordinal));

        var same = await RunAsync(null, "api", newer, "--since", newer);
        Assert.Contains("- Types: 0 added, 0 removed, 0 changed, 0 moved", same.Output);
        Assert.Contains("The declared public API of the two versions is the same", same.Output);

        var versioned = await RunAsync(null, "api", newer, "2.0.0", "--json");
        Assert.AreEqual("invalid-argument", Data(versioned.Output, "error").GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task Api_Since_ComparesTwoVersionsFromTheSourceWithOneVersionList()
    {
        using var source = DemoSource();
        var result = await RunAsync(source, "api", "Demo", "2.0.0", "--since", "1.0.0", "--source", Source);
        Assert.AreEqual(0, result.Exit, result.Error);
        Assert.StartsWith("# Demo 1.0.0 to 2.0.0\n\n- Before: Demo 1.0.0, published 2025-01-02T03:04:05Z, ", result.Output);
        Assert.AreEqual(1, source.Requests.Count(url => url == Registration + "demo/index.json"));
        Assert.AreEqual(2, source.Requests.Count(url => url.EndsWith(".nupkg", StringComparison.Ordinal)));
    }

    private static ApiType Type(string name, string? baseType, params string[] signatures)
        => new(name, "class", [], baseType, [], signatures.Select(signature =>
            new ApiMember(signature, "method", "public", false, "System.Void", [], [], [], signature)).ToImmutableArray());

    private static PackageAssembly Assembly(string name, params ApiType[] types)
        => new("lib/net10.0/" + name + ".dll", new(name, "1.0.0.0", null, null), null, null, false, [.. types]);

    [TestMethod]
    public void Compare_ReportsOnlyWhatDiffers()
    {
        ImmutableArray<PackageAssembly> before = [Assembly("A", Type("N.Same", null, "public System.Void M()"), Type("N.Gone", null, "public System.Void M()"),
            Type("N.Members", null, "public System.Void Keep()", "public System.Void Old(System.Int32 value)"), Type("N.Base", "N.Same"))];
        ImmutableArray<PackageAssembly> after = [Assembly("A", Type("N.Same", null, "public System.Void M()"), Type("N.New", null, "public System.Void M()"),
            Type("N.Members", null, "public System.Void Keep()", "public System.Void Old(System.Int64 value)"), Type("N.Base", "N.New"))];

        var changes = ApiComparison.Compare(before, after).AsImmutableArray();

        CollectionAssert.AreEqual(new[] { "N.Base:changed", "N.Gone:removed", "N.Members:changed", "N.New:added" },
            changes.Select(change => change.Name + ":" + change.Change).ToArray());
        var declaration = changes[0];
        Assert.AreEqual("class N.Base : N.Same", declaration.Before);
        Assert.AreEqual("class N.Base : N.New", declaration.After);
        Assert.IsEmpty(declaration.Removed);
        var members = changes[2];
        Assert.AreEqual(members.Before, members.After);
        CollectionAssert.AreEqual(new[] { "public System.Void Old(System.Int32 value)" }, members.Removed.ToArray());
        CollectionAssert.AreEqual(new[] { "public System.Void Old(System.Int64 value)" }, members.Added.ToArray());
        CollectionAssert.AreEqual(new[] { "public System.Void M()" }, changes[1].Removed.ToArray());
        Assert.IsNull(changes[3].Before);
    }

    [TestMethod]
    public void Compare_TypeMovedBetweenAssemblies_IsNoChange_AndRepeatedNamesStayApart()
    {
        var moved = ApiComparison.Compare([Assembly("A", Type("N.T", null, "public System.Void M()"))], [Assembly("B", Type("N.T", null, "public System.Void M()"))]);
        Assert.IsEmpty(moved);

        var repeated = ApiComparison.Compare(
            [Assembly("A", Type("N.T", null, "public System.Void M()")), Assembly("B", Type("N.T", null, "public System.Void M()"))],
            [Assembly("A", Type("N.T", null, "public System.Void M()")), Assembly("B", Type("N.T", null))]);
        var change = repeated.Single();
        Assert.AreEqual("N.T (B)", change.Name);
        CollectionAssert.AreEqual(new[] { "public System.Void M()" }, change.Removed.ToArray());
    }

    [TestMethod]
    public void Compare_StabilityChangesShowOnceWhereTheyWereDeclared()
    {
        static ApiType Marked(string? ofType, string? ofMember) => new("N.T", "class", [], null, [],
            [new ApiMember("M", "method", "public", false, "System.Void", [], [], [], "public System.Void M()") { Experimental = ofMember ?? ofType },
             new ApiMember("Keep", "method", "public", false, "System.Void", [], [], [], "public System.Void Keep()") { Experimental = ofType }])
        {
            Experimental = ofType
        };

        // A type that stops being experimental: its declaration changes, its members are not repeated.
        var graduated = ApiComparison.Compare([Assembly("A", Marked("EXP1", null))], [Assembly("A", Marked(null, null))]).Single();
        Assert.AreEqual("[experimental EXP1] class N.T", graduated.Before);
        Assert.AreEqual("class N.T", graduated.After);
        Assert.IsEmpty(graduated.Removed);
        Assert.IsEmpty(graduated.Added);

        // A member that stops being experimental in a stable type: one removed and one added line.
        var member = ApiComparison.Compare([Assembly("A", Marked(null, "EXP2"))], [Assembly("A", Marked(null, null))]).Single();
        Assert.AreEqual(member.Before, member.After);
        CollectionAssert.AreEqual(new[] { "[experimental EXP2] public System.Void M()" }, member.Removed.ToArray());
        CollectionAssert.AreEqual(new[] { "public System.Void M()" }, member.Added.ToArray());
    }

    [TestMethod]
    public void Declaration_ListsTypeParametersBasesAndConstraints()
    {
        var type = new ApiType("N.Box`1", "class", [new("T", ["class", "System.IDisposable", "new()"])], "N.Base", ["System.IDisposable"], [])
        {
            Modifiers = ["sealed"]
        };
        Assert.AreEqual("sealed class N.Box`1<T> : N.Base, System.IDisposable where T : class, System.IDisposable, new()", ApiText.Declaration(type));
        Assert.AreEqual("struct N.S", ApiText.Declaration(new("N.S", "struct", [], "System.ValueType", [], []) { Layout = "sequential" }));
    }

    [TestMethod]
    public async Task Api_BuildReferences_DoesNotConsumeMissingHintPathBeforeBuildFallbackAndHandlesEmptyHintPath()
    {
        var packagePath = Save("build-refs-fallback.1.0.0.nupkg", Package("BuildRefs", "1.0.0",
            ("lib/net10.0/BuildRefs.dll", Fixture),
            ("buildTransitive/net10.0/BuildRefs.targets", Encoding.UTF8.GetBytes("""
                <Project>
                  <ItemGroup>
                    <Reference Include="Extra.dll"><HintPath>$(MSBuildThisFileDirectory)sub/Extra.dll</HintPath></Reference>
                  </ItemGroup>
                </Project>
                """)),
            ("build/net10.0/BuildRefs.targets", Encoding.UTF8.GetBytes("""
                <Project>
                  <ItemGroup>
                    <Reference Include="Extra.dll"><HintPath></HintPath></Reference>
                  </ItemGroup>
                </Project>
                """)),
            ("build/net10.0/Extra.dll", Model)));

        var result = await RunAsync(null, "api", packagePath, "--json");
        Assert.AreEqual(0, result.Exit, result.Output + "\n" + result.Error);
        var assemblies = Data(result.Output, "api").GetProperty("assemblies").EnumerateArray()
            .Select(a => a.GetProperty("path").GetString()).ToArray();
        CollectionAssert.Contains(assemblies, "build/net10.0/Extra.dll");
    }

    [TestMethod]
    public async Task Feed_RejectsInvalidPackageId_AndArchiveRejectsDtdInNuspec()
    {
        using var source = DemoSource();
        using var feed = new PackageFeed(source);
        foreach (var badId in new[] { "../evil", "foo/bar", "a?b=1", "a#b", "" })
        {
            var ex = await Assert.ThrowsExactlyAsync<InspectionException>(() => feed.ReleasesAsync(Source, badId, context.CancellationToken));
            Assert.AreEqual("invalid-argument", ex.Code);
        }
        Assert.IsEmpty(source.Requests);

        var dtdError = Assert.ThrowsExactly<InspectionException>(() => PackageArchive.Read(CreateDtdPackage(), "evil.nupkg"));
        Assert.AreEqual("invalid-artifact", dtdError.Code);

        static byte[] CreateDtdPackage()
        {
            using var dtdPackage = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(dtdPackage, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                using var writer = new StreamWriter(zip.CreateEntry("Evil.nuspec").Open());
                writer.Write("<!DOCTYPE package [<!ENTITY x '1'>]><package><metadata><id>&x;</id><version>1.0.0</version></metadata></package>");
            }
            return dtdPackage.ToArray();
        }
    }

    [TestMethod]
    public async Task Api_Since_ComparesLocalNupkgAgainstFeedVersion_AndShowsBothIdsForCrossPackageDiff()
    {
        using var source = DemoSource();
        var localNew = Save("Demo.2.0.0.nupkg", Package("Demo", "2.0.0", ("lib/net11.0/Demo.dll", Fixture)));
        var vsFeed = await RunAsync(source, "api", localNew, "--since", "1.0.0", "--source", Source);
        Assert.AreEqual(0, vsFeed.Exit, vsFeed.Error + vsFeed.Output);
        Assert.StartsWith("# Demo 1.0.0 to 2.0.0\n", vsFeed.Output);

        var otherPkg = Save("Other.3.0.0.nupkg", Package("Other", "3.0.0", ("lib/net11.0/Other.dll", Model)));
        var cross = await RunAsync(null, "api", otherPkg, "--since", localNew);
        Assert.AreEqual(0, cross.Exit, cross.Error + cross.Output);
        Assert.StartsWith("# Demo 2.0.0 to Other 3.0.0\n", cross.Output);
    }

    [TestMethod]
    public void Compare_DisambiguatesDuplicateTypeWithSameAssemblyIdentityByPath()
    {
        var libBefore = new PackageAssembly("lib/net10.0/A.dll", new("A", "1.0.0.0", null, null), null, null, false, [Type("N.T", null, "public System.Void M()")]);
        var buildBefore = new PackageAssembly("build/net10.0/A.dll", new("A", "1.0.0.0", null, null), null, null, false, [Type("N.T", null, "public System.Void M()")]);
        var buildAfter = new PackageAssembly("build/net10.0/A.dll", new("A", "1.0.0.0", null, null), null, null, false, [Type("N.T", null, "public System.Void M2()")]);

        var changes = ApiComparison.Compare([libBefore, buildBefore], [libBefore, buildAfter]).AsImmutableArray();
        var change = Assert.ContainsSingle(changes);
        Assert.AreEqual("N.T (A, build/net10.0/A.dll)", change.Name);
        CollectionAssert.AreEqual(new[] { "public System.Void M()" }, change.Removed.ToArray());
        CollectionAssert.AreEqual(new[] { "public System.Void M2()" }, change.Added.ToArray());
    }
}
