using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using NuGet.Frameworks;
using NuGet.Versioning;

namespace RefTrace.Core;

public sealed record PackageRelease(string Version, bool Listed, string? Published, string ContentUrl);

// A package file and where it came from. Published and Listed are null for a local file.
public sealed record PackageFile(string Source, byte[] Bytes, string? Published = null, bool? Listed = null);

// ReferencedBy names the package's build file whose <Reference> item brings the assembly in; null for lib/ and ref/.
public sealed record PackageEntry(string Path, byte[] Bytes, string? ReferencedBy = null);

public sealed record PackageContents(string Id, string Version, string Sha256, string Framework,
    IReadOnlyList<string> Frameworks, IReadOnlyList<PackageEntry> Assemblies);

public sealed record PackageDiffDependency(string Framework, string Id, string Version);

public sealed record PackageDiffSnapshot(
    string Id,
    string Version,
    string Source,
    string Sha256,
    string? Description,
    string? Tags,
    string? SelectedFramework,
    IReadOnlyList<string> Frameworks,
    IReadOnlyList<PackageEntry> Assemblies,
    IReadOnlyDictionary<string, string> Files,
    IReadOnlyList<PackageDiffDependency> Dependencies);

// Reads a NuGet V3 source: the service index names the registration resource, the registration lists each
// version with its listed flag, publish date and package URL.
public sealed partial class PackageFeed : IDisposable
{
    public const string NuGetOrg = "https://api.nuget.org/v3/index.json";
    internal const int MaxBytes = 256 * 1024 * 1024;
    private const int MaxPackageIdLength = 100;

    private static readonly string[] RegistrationTypes =
        ["RegistrationsBaseUrl/3.6.0", "RegistrationsBaseUrl/Versioned", "RegistrationsBaseUrl/3.4.0", "RegistrationsBaseUrl"];

    private readonly HttpClient _client;
    // The handler this feed creates when the caller passes none; a handler the caller passes stays the caller's.
    private readonly SocketsHttpHandler? _ownHandler;

    public PackageFeed(HttpMessageHandler? handler = null)
    {
        _client = new HttpClient(handler ?? (_ownHandler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }),
            disposeHandler: false)
        {
            Timeout = TimeSpan.FromSeconds(100),
            MaxResponseContentBufferSize = MaxBytes
        };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("RefTrace");
    }

    public void Dispose()
    {
        _client.Dispose();
        _ownHandler?.Dispose();
    }

    public async Task<IReadOnlyList<PackageRelease>> ReleasesAsync(string source, string id, CancellationToken token)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxPackageIdLength || !ValidPackageId().IsMatch(id))
            throw new InspectionException("invalid-argument", $"'{id}' is not a valid NuGet package ID.", id);
        string? registration = null;
        using (var index = await JsonAsync(source, token).ConfigureAwait(false))
        {
            var resources = Property(index.RootElement, "resources", JsonValueKind.Array, source).EnumerateArray().ToArray();
            foreach (var wanted in RegistrationTypes)
            {
                registration = resources.Where(resource => resource.ValueKind == JsonValueKind.Object
                        && resource.TryGetProperty("@type", out var type) && type.ValueKind == JsonValueKind.String
                        && string.Equals(type.GetString(), wanted, StringComparison.Ordinal))
                    .Select(resource => Property(resource, "@id", JsonValueKind.String, source).GetString()).FirstOrDefault();
                if (registration is not null) break;
            }
        }
        if (registration is null)
            throw new InspectionException("invalid-artifact", "The source's service index names no package registration resource.", source);

        var url = registration.TrimEnd('/') + "/" + id.ToLowerInvariant() + "/index.json";
        var releases = new List<PackageRelease>();
        using var root = await JsonAsync(url, token,
            () => new InspectionException("package-not-found", $"The source has no package '{id}'.", id)).ConfigureAwait(false);
        foreach (var page in Property(root.RootElement, "items", JsonValueKind.Array, url).EnumerateArray())
        {
            if (page.TryGetProperty("items", out var inline))
            {
                AddReleases(releases, inline, url);
                continue;
            }
            // A long version history is split into pages that are fetched one by one.
            var pageUrl = Property(page, "@id", JsonValueKind.String, url).GetString()!;
            using var loaded = await JsonAsync(pageUrl, token).ConfigureAwait(false);
            AddReleases(releases, Property(loaded.RootElement, "items", JsonValueKind.Array, pageUrl), pageUrl);
        }
        return releases;
    }

    // Without a version: the newest listed stable release, or the newest listed release with prerelease.
    // An explicit version is taken even when it is unlisted.
    public static PackageRelease Select(string id, IReadOnlyList<PackageRelease> releases, string? version, bool prerelease)
    {
        var parsed = releases.Select(release => (Release: release, Version: NuGetVersion.TryParse(release.Version, out var value) ? value : null))
            .Where(item => item.Version is not null).Select(item => (item.Release, Version: item.Version!))
            .OrderBy(item => item.Version, VersionComparer.VersionRelease).ToArray();
        var newestListed = parsed.Where(item => item.Release.Listed).Select(item => item.Release.Version).Reverse().Take(10).ToArray();
        if (version is not null)
        {
            if (!NuGetVersion.TryParse(version, out var wanted))
                throw new InspectionException("invalid-argument", $"'{version}' is not a NuGet version.", version);
            var match = parsed.LastOrDefault(item => VersionComparer.VersionRelease.Equals(item.Version, wanted)).Release;
            return match ?? throw new InspectionException("version-not-found",
                $"The source has no version {wanted.ToNormalizedString()} of '{id}'. The newest listed versions are given as candidates.", version, newestListed);
        }
        var selected = parsed.LastOrDefault(item => item.Release.Listed && (prerelease || !item.Version.IsPrerelease)).Release;
        return selected ?? throw new InspectionException("version-not-found", prerelease
            ? $"The source lists no version of '{id}'."
            : $"The source lists no stable version of '{id}'. Pass --prerelease or name a version.", id, newestListed);
    }

    public async Task<PackageFile> DownloadAsync(PackageRelease release, CancellationToken token)
    {
        var bytes = await SendAsync(release.ContentUrl, async content =>
        {
            var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var lifetime = stream.ConfigureAwait(false);
            return await PackageArchive.ReadBoundedAsync(stream, content.Headers.ContentLength ?? 0, MaxBytes,
                release.ContentUrl, release.ContentUrl, token).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
        return new(release.ContentUrl, bytes, release.Published, release.Listed);
    }

    private static void AddReleases(List<PackageRelease> releases, JsonElement leaves, string url)
    {
        if (leaves.ValueKind != JsonValueKind.Array)
            throw new InspectionException("invalid-artifact", "The package registration has an unexpected shape.", url);
        foreach (var leaf in leaves.EnumerateArray())
        {
            var entry = Property(leaf, "catalogEntry", JsonValueKind.Object, url);
            var content = leaf.TryGetProperty("packageContent", out var onLeaf) && onLeaf.ValueKind == JsonValueKind.String ? onLeaf
                : Property(entry, "packageContent", JsonValueKind.String, url);
            var listed = !entry.TryGetProperty("listed", out var flag) || flag.ValueKind != JsonValueKind.False;
            var published = entry.TryGetProperty("published", out var date) && date.ValueKind == JsonValueKind.String ? date.GetString() : null;
            if (DateTimeOffset.TryParse(published, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant))
                published = instant.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            releases.Add(new(Property(entry, "version", JsonValueKind.String, url).GetString()!, listed, published, content.GetString()!));
        }
    }

    private static JsonElement Property(JsonElement element, string name, JsonValueKind kind, string url)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == kind
            ? value
            : throw new InspectionException("invalid-artifact", $"The package source's answer has no '{name}' of the expected kind.", url);

    private Task<JsonDocument> JsonAsync(string url, CancellationToken token, Func<InspectionException>? notFound = null)
        => SendAsync(url, async content =>
        {
            var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var lifetime = stream.ConfigureAwait(false);
            var bytes = await PackageArchive.ReadBoundedAsync(stream, content.Headers.ContentLength ?? 0, MaxBytes,
                url, url, token).ConfigureAwait(false);
            return JsonDocument.Parse(bytes);
        }, token, notFound);

    private async Task<T> SendAsync<T>(string url, Func<HttpContent, Task<T>> read, CancellationToken token,
        Func<InspectionException>? notFound = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
            throw new InspectionException("invalid-argument", "A package source is read over HTTPS only.", url);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await _client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound && notFound is not null) throw notFound();
                var busy = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
                if (busy && attempt < 2)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt + 1), token).ConfigureAwait(false);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw new InspectionException("feed-unavailable",
                        $"The package source answered HTTP {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}.", url);
                return await read(response.Content).ConfigureAwait(false);
            }
            catch (HttpRequestException exception)
            {
                throw new InspectionException("feed-unavailable", "The package source could not be read: " + exception.Message, url);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new InspectionException("timeout", "The package source did not answer in time.", url);
            }
        }
    }

    [GeneratedRegex(@"^\w+(?:[_.-]\w+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidPackageId();
}

public static class PackageArchive
{
    // Picks one framework folder and, for each DLL name in it, the reference assembly under ref/ when the
    // package has one, otherwise the implementation under lib/, plus assemblies its build files reference for
    // that framework. Satellite and native folders are not read.
    public static PackageContents Read(byte[] package, string source, string? framework = null)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(package, writable: false), ZipArchiveMode.Read);
            var specs = archive.Entries.Where(entry => !entry.FullName.Contains('/', StringComparison.Ordinal)
                && entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (specs.Length != 1)
                throw new InspectionException("invalid-artifact", "A NuGet package has exactly one .nuspec file at its root.", source);
            var (id, version) = Identity(specs[0], source);

            var libraries = archive.Entries.Select(entry => (Entry: entry, Parts: entry.FullName.Split('/')))
                .Where(item => item.Parts.Length == 3 && item.Parts[0] is "ref" or "lib"
                    && item.Parts[2].EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToArray();
            var frameworks = libraries.Select(item => item.Parts[1]).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(Rank).ThenBy(name => name, StringComparer.Ordinal).ToArray();
            if (frameworks.Length == 0)
                throw new InspectionException("unsupported-artifact", "The package has no assemblies in a framework folder under lib/ or ref/.", source);
            var selected = framework is null ? frameworks[0]
                : frameworks.FirstOrDefault(name => string.Equals(name, framework, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InspectionException("target-not-found",
                        $"The package has no assemblies for '{framework}'. Its framework folders are given as candidates.", framework, frameworks);

            var assemblies = libraries.Where(item => string.Equals(item.Parts[1], selected, StringComparison.OrdinalIgnoreCase))
                .GroupBy(item => item.Parts[2], StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderBy(item => item.Parts[0] == "ref" ? 0 : 1).First().Entry)
                .Select(entry => new PackageEntry(entry.FullName, Bytes(entry, source))).ToList();
            assemblies.AddRange(BuildReferences(archive, selected, assemblies, source));
            return new(id, version, Convert.ToHexStringLower(SHA256.HashData(package)), selected, frameworks,
                assemblies.OrderBy(entry => entry.Path, StringComparer.Ordinal).ToArray());
        }
        catch (InvalidDataException)
        {
            throw new InspectionException("invalid-artifact", "The file is not a NuGet package: it is no readable zip archive.", source);
        }
    }

    // Satellite assemblies hold translations and no code; their files are compared like all others.
    public static bool IsAssemblyFile(string path)
        => (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
           && !path.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase);

    // Reads archive file hashes, .nuspec metadata/dependencies, and the assemblies for `ref diff`: those of one framework
    // folder of lib/ and ref/, and every other DLL of the package (analyzers/, tools/, tasks/). lib/ comes first, because
    // an assembly in ref/ has no method bodies.
    public static PackageDiffSnapshot ReadForDiff(byte[] package, string source, string? framework = null)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(package, writable: false), ZipArchiveMode.Read);
            var specs = archive.Entries.Where(entry => !entry.FullName.Contains('/', StringComparison.Ordinal)
                && entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (specs.Length != 1)
                throw new InspectionException("invalid-artifact", "A NuGet package has exactly one .nuspec file at its root.", source);

            var (id, version, description, tags, dependencies) = ReadNuspec(specs[0], source);
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in archive.Entries.Where(entry => !string.IsNullOrEmpty(entry.Name))
                .OrderBy(entry => entry.FullName, StringComparer.Ordinal))
            {
                files[entry.FullName] = Convert.ToHexStringLower(SHA256.HashData(Bytes(entry, source)));
            }

            var libraries = archive.Entries.Select(entry => (Entry: entry, Parts: entry.FullName.Split('/')))
                .Where(item => item.Parts.Length == 3 && item.Parts[0] is "ref" or "lib"
                    && item.Parts[2].EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToArray();
            var frameworks = libraries.Select(item => item.Parts[1]).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(Rank).ThenBy(name => name, StringComparer.Ordinal).ToArray();

            string? selected = null;
            List<PackageEntry> assemblies = [];
            if (frameworks.Length > 0)
            {
                selected = framework is null ? frameworks[0]
                    : frameworks.FirstOrDefault(name => string.Equals(name, framework, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InspectionException("target-not-found",
                            $"The package has no assemblies for '{framework}'. Its framework folders are given as candidates.", framework, frameworks);
                assemblies.AddRange(libraries.Where(item => string.Equals(item.Parts[1], selected, StringComparison.OrdinalIgnoreCase))
                    .GroupBy(item => item.Parts[2], StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.OrderBy(item => item.Parts[0] == "lib" ? 0 : 1).First().Entry)
                    .Select(entry => new PackageEntry(entry.FullName, Bytes(entry, source))));
                assemblies.AddRange(BuildReferences(archive, selected, assemblies, source));
            }
            else if (framework is not null)
            {
                throw new InspectionException("target-not-found",
                    $"The package has no lib/ or ref/ framework folder '{framework}'.", framework, []);
            }
            var others = archive.Entries.Except(libraries.Select(static item => item.Entry)).Where(static entry => IsAssemblyFile(entry.FullName))
                .ExceptBy(assemblies.Select(static entry => entry.Path).ToArray(), static entry => entry.FullName, StringComparer.Ordinal);
            assemblies.AddRange(others.Select(entry => new PackageEntry(entry.FullName, Bytes(entry, source))));

            return new(id, version, source, Convert.ToHexStringLower(SHA256.HashData(package)), description, tags,
                selected, frameworks, assemblies.OrderBy(entry => entry.Path, StringComparer.Ordinal).ToArray(), files, dependencies);
        }
        catch (InvalidDataException)
        {
            throw new InspectionException("invalid-artifact", "The file is not a NuGet package: it is no readable zip archive.", source);
        }
    }

    // A package can hand a consumer an assembly through its build files instead of lib/: a <Reference> item
    // with a HintPath next to the .targets or .props file. MSTest.TestFramework does this for
    // MSTest.TestFramework.Extensions.dll on net8.0 and net9.0. Conditions in the build file can select another
    // copy (a platform subfolder); the copy beside the build file is the one read here. Task assemblies
    // (<UsingTask>) are not references and stay out.
    private static IEnumerable<PackageEntry> BuildReferences(ZipArchive archive, string framework,
        IReadOnlyCollection<PackageEntry> selected, string source)
    {
        var taken = selected.Select(entry => entry.Path[(entry.Path.LastIndexOf('/') + 1)..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries) files.TryAdd(entry.FullName, entry);
        foreach (var folder in new[] { "buildTransitive", "build" })
        {
            var prefix = folder + "/" + framework + "/";
            var buildFiles = archive.Entries.Where(entry => entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && !entry.FullName[prefix.Length..].Contains('/', StringComparison.Ordinal)
                    && (entry.FullName.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
                        || entry.FullName.EndsWith(".props", StringComparison.OrdinalIgnoreCase)))
                .OrderBy(entry => entry.FullName, StringComparer.Ordinal);
            foreach (var buildFile in buildFiles)
            {
                XDocument document;
                try
                {
                    using var stream = buildFile.Open();
                    document = LoadXml(stream);
                }
                catch (XmlException)
                {
                    continue;
                }
                foreach (var reference in document.Descendants().Where(element => element.Name.LocalName == "Reference"))
                {
                    var hintPath = reference.Elements().FirstOrDefault(element => element.Name.LocalName == "HintPath")?.Value;
                    var hint = string.IsNullOrWhiteSpace(hintPath) ? reference.Attribute("Include")?.Value ?? "" : hintPath;
                    var name = hint[(hint.LastIndexOfAny(['/', '\\', ')']) + 1)..].Trim();
                    if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                    var directory = buildFile.FullName[..(buildFile.FullName.LastIndexOf('/') + 1)];
                    if (files.TryGetValue(directory + name, out var assembly) && taken.Add(name))
                        yield return new(assembly.FullName, Bytes(assembly, source), buildFile.FullName);
                }
            }
        }
    }

    private static (string Id, string Version, string? Description, string? Tags, IReadOnlyList<PackageDiffDependency> Dependencies)
        ReadNuspec(ZipArchiveEntry spec, string source)
    {
        try
        {
            using var stream = spec.Open();
            var metadata = LoadXml(stream).Root?.Elements().FirstOrDefault(element => element.Name.LocalName == "metadata");
            var id = metadata?.Elements().FirstOrDefault(element => element.Name.LocalName == "id")?.Value;
            var version = metadata?.Elements().FirstOrDefault(element => element.Name.LocalName == "version")?.Value;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version))
                throw new InspectionException("invalid-artifact", "The package's .nuspec names no ID and version.", source);
            var description = metadata?.Elements().FirstOrDefault(element => element.Name.LocalName == "description")?.Value?.Trim();
            var tags = metadata?.Elements().FirstOrDefault(element => element.Name.LocalName == "tags")?.Value?.Trim();
            var deps = new List<PackageDiffDependency>();
            var depsElement = metadata?.Elements().FirstOrDefault(element => element.Name.LocalName == "dependencies");
            if (depsElement is not null)
            {
                foreach (var child in depsElement.Elements())
                {
                    if (child.Name.LocalName == "dependency")
                    {
                        var depId = child.Attribute("id")?.Value;
                        if (!string.IsNullOrWhiteSpace(depId))
                            deps.Add(new("(any)", depId.Trim(), child.Attribute("version")?.Value?.Trim() ?? ""));
                    }
                    else if (child.Name.LocalName == "group")
                    {
                        var tfm = child.Attribute("targetFramework")?.Value?.Trim();
                        var groupName = string.IsNullOrEmpty(tfm) ? "(any)" : tfm;
                        foreach (var dep in child.Elements().Where(e => e.Name.LocalName == "dependency"))
                        {
                            var depId = dep.Attribute("id")?.Value;
                            if (!string.IsNullOrWhiteSpace(depId))
                                deps.Add(new(groupName, depId.Trim(), dep.Attribute("version")?.Value?.Trim() ?? ""));
                        }
                    }
                }
            }
            return (id.Trim(), version.Trim(), string.IsNullOrEmpty(description) ? null : description,
                string.IsNullOrEmpty(tags) ? null : tags,
                deps.OrderBy(d => d.Framework, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Id, StringComparer.OrdinalIgnoreCase).ToArray());
        }
        catch (XmlException)
        {
            throw new InspectionException("invalid-artifact", "The package's .nuspec is not readable XML.", source);
        }
    }

    private static (string Id, string Version) Identity(ZipArchiveEntry spec, string source)
    {
        try
        {
            using var stream = spec.Open();
            var metadata = LoadXml(stream).Root?.Elements().FirstOrDefault(element => element.Name.LocalName == "metadata");
            var id = metadata?.Elements().FirstOrDefault(element => element.Name.LocalName == "id")?.Value;
            var version = metadata?.Elements().FirstOrDefault(element => element.Name.LocalName == "version")?.Value;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version))
                throw new InspectionException("invalid-artifact", "The package's .nuspec names no ID and version.", source);
            return (id.Trim(), version.Trim());
        }
        catch (XmlException)
        {
            throw new InspectionException("invalid-artifact", "The package's .nuspec is not readable XML.", source);
        }
    }

    private static byte[] Bytes(ZipArchiveEntry entry, string source)
    {
        if (entry.Length < 0 || entry.Length > PackageFeed.MaxBytes)
            throw new InspectionException("invalid-artifact", $"'{entry.FullName}' has an invalid or oversized length (max 256 MiB).", source);
        using var stream = entry.Open();
        return ReadBounded(stream, entry.Length, PackageFeed.MaxBytes, entry.FullName, source);
    }

    private static XDocument LoadXml(Stream stream)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader);
    }

    internal static byte[] ReadBounded(Stream stream, long declaredLength, int maxBytes, string entryName, string source)
    {
        if (declaredLength < 0 || declaredLength > maxBytes)
            throw new InspectionException("invalid-artifact", $"'{entryName}' has an invalid or oversized length (max 256 MiB).", source);
        using var buffer = new MemoryStream((int)Math.Min(declaredLength, 1024 * 1024));
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InspectionException("invalid-artifact", $"'{entryName}' is larger than 256 MiB.", source);
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, long declaredLength, int maxBytes, string entryName, string source, CancellationToken token)
    {
        if (declaredLength < 0 || declaredLength > maxBytes)
            throw new InspectionException("invalid-artifact", $"'{entryName}' has an invalid or oversized length (max 256 MiB).", source);
        using var buffer = new MemoryStream((int)Math.Min(declaredLength, 1024 * 1024));
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InspectionException("invalid-artifact", $"'{entryName}' is larger than 256 MiB.", source);
            await buffer.WriteAsync(chunk.AsMemory(0, read), token).ConfigureAwait(false);
        }
        return buffer.ToArray();
    }

    // Newest .NET first, then .NET Standard, then .NET Framework; a platform-specific folder ranks below
    // the platform-neutral ones.
    private static (int Neutral, int Family, Version Version) Rank(string folder)
    {
        NuGetFramework parsed;
        try
        {
            parsed = NuGetFramework.ParseFolder(folder);
        }
        catch (ArgumentException)
        {
            return (0, 0, new Version(0, 0));
        }
        var family = parsed.Framework switch
        {
            FrameworkConstants.FrameworkIdentifiers.NetCoreApp => 3,
            FrameworkConstants.FrameworkIdentifiers.NetStandard => 2,
            FrameworkConstants.FrameworkIdentifiers.Net => 1,
            _ => 0
        };
        return (parsed.HasPlatform ? 0 : 1, family, parsed.Version);
    }
}
