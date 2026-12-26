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
    // The error code of an issue the tracker does not know, which makes the annotation that names it none.
    public const string NotFound = "issue-not-found";

    // The API address that answers for an issue URL; null for a tracker RefTrace does not read.
    public static Uri? ApiOf(string url)
    {
        if (GitHub().Match(url) is { Success: true } github)
        {
            var owner = github.Groups["owner"].Value;
            var repo = github.Groups["repo"].Value;
            if (owner is "." or ".." || repo is "." or "..") return null;
            return new($"https://api.github.com/repos/{owner}/{repo}/issues/{github.Groups["number"].Value}");
        }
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
            if (api.Host == "api.github.com" && SolutionFolder.Text(root, "state") is ("closed" or "open") and var state)
                return state == "closed";
            if (api.Host == "youtrack.jetbrains.com" && root.ValueKind == JsonValueKind.Object && root.TryGetProperty("resolved", out var resolved)
                && resolved.ValueKind is JsonValueKind.Number or JsonValueKind.Null)
                return resolved.ValueKind == JsonValueKind.Number;
        }
        catch (JsonException) { }
        throw new InspectionException("invalid-artifact", "The issue tracker's answer does not say whether the issue is closed.", api.ToString());
    }

    // GitHub answers without a token, 60 times an hour for one address; GITHUB_TOKEN or GH_TOKEN, when set, raises that.
    public static async Task<string> DownloadAsync(Uri api, CancellationToken token)
    {
        using var handler = new SocketsHttpHandler();
        handler.AutomaticDecompression = DecompressionMethods.All;
        using var client = new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RefTrace");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        var secret = api.Host == "api.github.com"
            ? new[] { "GITHUB_TOKEN", "GH_TOKEN" }
                .Select(Environment.GetEnvironmentVariable)
                .Select(static value => value?.Trim())
                .FirstOrDefault(static value => !string.IsNullOrEmpty(value))
            : null;
        if (secret is not null)
        {
            try { client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret); }
            catch (FormatException)
            {
                throw new InspectionException("invalid-argument", "GITHUB_TOKEN or GH_TOKEN contains invalid HTTP header characters.", api.ToString());
            }
        }
        try
        {
            using var response = await client.GetAsync(api, token).ConfigureAwait(false);
            // GitHub answers 404 for an issue that does not exist, and also for one in a private repository that the
            // request may not read: without a token that is no answer. YouTrack answers 404 for an ID it does not know.
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw api.Host == "api.github.com" && secret is null
                    ? new InspectionException("feed-unavailable", "GitHub answered HTTP 404: no such issue, or a private repository, which needs GITHUB_TOKEN or GH_TOKEN", api.ToString())
                    : new InspectionException(NotFound, "the tracker knows no such issue (HTTP 404)"
                        + (api.Host == "api.github.com" ? ", or the token may not read it" : ""), api.ToString());
            if (!response.IsSuccessStatusCode)
                throw new InspectionException("feed-unavailable",
                    $"The issue tracker answered HTTP {((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture)}.", api.ToString());
            return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new InspectionException("feed-unavailable", "The issue tracker could not be reached: " + exception.Message, api.ToString());
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InspectionException("timeout", "The issue tracker did not answer in time.", api.ToString());
        }
    }

    [GeneratedRegex(@"^https://github\.com/(?<owner>[\w.\-]+)/(?<repo>[\w.\-]+)/(?:issues|pull)/(?<number>\d+)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitHub();

    [GeneratedRegex(@"^https://youtrack\.jetbrains\.com/issue/(?<id>[A-Za-z][A-Za-z0-9_]*-\d+)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex YouTrack();
}
