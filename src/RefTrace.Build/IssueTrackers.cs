using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using RefTrace.Core;

namespace RefTrace.Build;

// Whether the issue a trigger names is closed: a GitHub issue or pull request through GitHub's REST API, a
// YouTrack issue through JetBrains' YouTrack API. Only `ref suppressions --online` asks; the gate stays offline.
public static partial class IssueTrackers
{
    // The API address that answers for an issue URL; null for a tracker RefTrace does not read.
    public static Uri? ApiOf(string url)
    {
        if (GitHub().Match(url) is { Success: true } github)
            return new($"https://api.github.com/repos/{github.Groups["owner"].Value}/{github.Groups["repo"].Value}/issues/{github.Groups["number"].Value}");
        if (YouTrack().Match(url) is { Success: true } youtrack)
            return new($"https://youtrack.jetbrains.com/api/issues/{youtrack.Groups["id"].Value}?fields=idReadable,resolved");
        return null;
    }

    // True when the API's answer says the issue is closed or resolved, false when it is open.
    public static bool IsClosed(Uri api, string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (api.Host == "api.github.com" && SolutionFolder.Text(root, "state") is { } state) return state == "closed";
            if (api.Host == "youtrack.jetbrains.com" && root.ValueKind == JsonValueKind.Object && root.TryGetProperty("resolved", out var resolved))
                return resolved.ValueKind == JsonValueKind.Number;
        }
        catch (JsonException) { }
        throw new InspectionException("invalid-artifact", "The issue tracker's answer does not say whether the issue is closed.", api.ToString());
    }

    // GitHub answers without a token, 60 times an hour for one address; GITHUB_TOKEN or GH_TOKEN, when set, raises that.
    public static async Task<string> DownloadAsync(Uri api, CancellationToken token)
    {
        using var client = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All });
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RefTrace");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        if (api.Host == "api.github.com"
            && (Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? Environment.GetEnvironmentVariable("GH_TOKEN")) is { Length: not 0 } secret)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        try
        {
            using var response = await client.GetAsync(api, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InspectionException("feed-unavailable",
                    $"The issue tracker answered HTTP {((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture)}.", api.ToString());
            return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new InspectionException("feed-unavailable", "The issue tracker could not be reached: " + exception.Message, api.ToString());
        }
        catch (TaskCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InspectionException("timeout", "The issue tracker did not answer in time.", api.ToString());
        }
    }

    [GeneratedRegex(@"^https://github\.com/(?<owner>[\w.\-]+)/(?<repo>[\w.\-]+)/(?:issues|pull)/(?<number>\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitHub();

    [GeneratedRegex(@"^https://youtrack\.jetbrains\.com/issue/(?<id>[A-Za-z]+-\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex YouTrack();
}
