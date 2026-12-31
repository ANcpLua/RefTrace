using System.Globalization;

namespace RefTrace.Cli;

internal static class CliText
{
    internal static string Plural(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";

    internal static string Place(string path, int line)
        => string.IsNullOrEmpty(path) ? "(no file)" : line <= 0 ? path : $"{path}:{line.ToString(CultureInfo.InvariantCulture)}";

    internal static string OneLine(string message)
    {
        var text = message.Trim();
        var end = text.IndexOfAny(['\r', '\n']);
        return end < 0 ? text : text[..end].TrimEnd() + " …";
    }

    internal static string Time(double seconds) => seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";

    internal static string ShownSolution(string root, string solution)
        => Path.GetRelativePath(Path.GetDirectoryName(root) ?? root, solution).Replace('\\', '/');

    internal static string SdkLabel(string sdkVersion, string? globalJson, string? pinnedSdkVersion)
        => pinnedSdkVersion is null || globalJson is null ? $"SDK {sdkVersion}"
            : pinnedSdkVersion == sdkVersion ? $"SDK {sdkVersion}, pinned by {globalJson}"
            : $"SDK {sdkVersion} ({globalJson} pins {pinnedSdkVersion})";
}
