using System.Text.Json;
using NuGet.Versioning;

namespace RefTrace.Core;

// The one answer to "is there a newer version": versions order by NuGet's rules, a stable version is compared
// with stable releases, and a prerelease with prereleases too, as `dotnet list package --outdated` does.
// `ref versions`, through it `ref review`, and `ref outdated` all ask here.
public static class ReleaseCatalog
{
    public static PackageReleaseReport Read(string path, string current, bool prerelease = false)
    {
        using var stream = File.OpenRead(path);
        return Read(stream, Path.GetFullPath(path), current, prerelease);
    }

    public static PackageReleaseReport Read(Stream stream, string sourcePath, string current, bool prerelease = false)
    {
        if (!NuGetVersion.TryParse(current, out var installed))
            throw new InspectionException("invalid-argument", "The current package version is not a NuGet version.");
        JsonDocument document;
        try { document = JsonDocument.Parse(stream); }
        catch (JsonException error)
        {
            throw new InspectionException("invalid-artifact", "The package index is not valid JSON: " + error.Message, sourcePath);
        }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("versions", out var items) || items.ValueKind != JsonValueKind.Array)
                throw new InspectionException("invalid-artifact", "Expected a NuGet flat-container index with a versions array.", sourcePath);
            var versions = new List<NuGetVersion>();
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || !NuGetVersion.TryParse(item.GetString(), out var version))
                    throw new InspectionException("invalid-artifact", "The package index contains an invalid NuGet version.", sourcePath);
                versions.Add(version);
            }
            var ordered = versions.Distinct(VersionComparer.VersionRelease)
                .OrderBy(version => version, VersionComparer.VersionRelease).ToArray();
            var stable = ordered.LastOrDefault(version => !version.IsPrerelease);
            var preview = ordered.LastOrDefault(version => version.IsPrerelease);
            var latest = ordered.LastOrDefault(version => Counts(version, installed, prerelease));
            ReleaseDecision decision = latest is not null && VersionComparer.VersionRelease.Compare(latest, installed) > 0
                ? new UpgradeRelease(latest.ToNormalizedString(), latest.IsPrerelease)
                : new KeepRelease(installed.ToNormalizedString());
            return new(sourcePath, installed.ToNormalizedString(), stable?.ToNormalizedString(),
                preview?.ToNormalizedString(), decision.Version, decision.Reason);
        }
    }

    // The newest of the versions that `current` is compared with, as the source spells it; null when there is
    // none. It can be older than `current`: Compare says whether it is a step forward.
    public static string? Newest(IEnumerable<string> versions, string current, bool prerelease = false)
    {
        if (!NuGetVersion.TryParse(current, out var installed)) return null;
        string? newest = null;
        NuGetVersion? newestVersion = null;
        foreach (var text in versions)
        {
            if (!NuGetVersion.TryParse(text, out var version) || !Counts(version, installed, prerelease)) continue;
            if (newestVersion is not null && VersionComparer.VersionRelease.Compare(version, newestVersion) <= 0) continue;
            (newest, newestVersion) = (text, version);
        }
        return newest;
    }

    public static bool IsVersion(string version) => NuGetVersion.TryParse(version, out _);

    public static bool IsPrerelease(string version) => NuGetVersion.TryParse(version, out var parsed) && parsed.IsPrerelease;

    // NuGet's order: 1.0 equals 1.0.0.0, a prerelease comes before its release, and numeric labels compare as
    // numbers. A text that is no version comes first.
    public static int Compare(string first, string second)
    {
        var left = NuGetVersion.TryParse(first, out var a) ? a : null;
        var right = NuGetVersion.TryParse(second, out var b) ? b : null;
        if (left is null || right is null) return (left is null ? 0 : 1) - (right is null ? 0 : 1);
        return VersionComparer.VersionRelease.Compare(left, right);
    }

    // The size of the step from one version to another: the first number that differs.
    public static string Step(string current, string latest)
    {
        if (!NuGetVersion.TryParse(current, out var from) || !NuGetVersion.TryParse(latest, out var to)) return "unknown";
        if (from.Major != to.Major) return "major";
        if (from.Minor != to.Minor) return "minor";
        if (from.Patch != to.Patch) return "patch";
        return from.Revision != to.Revision ? "revision" : "prerelease";
    }

    // The lower bound of a NuGet version range (such as "[8.0.1, )" or ">= 8.0.1"), or null when none can be read.
    public static string? RangeMinimum(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return null;
        var trimmed = requested.Trim();
        if (VersionRange.TryParse(trimmed, out var range))
            return range.MinVersion?.ToNormalizedString();
        var suffix = trimmed.StartsWith(">=", StringComparison.Ordinal) ? trimmed[2..]
            : trimmed.StartsWith('>') ? trimmed[1..]
            : null;
        if (suffix is not null && NuGetVersion.TryParse(suffix.Trim(), out var parsed))
            return parsed.ToNormalizedString();
        return null;
    }

    private static bool Counts(SemanticVersion candidate, SemanticVersion installed, bool prerelease)
        => !candidate.IsPrerelease || prerelease || installed.IsPrerelease;
}
