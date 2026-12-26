using System.Net;
using System.Text.Json;

namespace RefTrace.Core;

// One .NET release channel, such as 11.0, with the newest SDK it has released.
public sealed record SdkChannel(string Channel, string LatestSdk);

// Microsoft's index of .NET releases. It names the newest SDK of every channel, which no NuGet source lists.
public static class DotNetReleases
{
    public const string IndexUrl = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json";

    public static async Task<string> DownloadIndexAsync(CancellationToken token)
    {
        using var handler = new SocketsHttpHandler();
        handler.AutomaticDecompression = DecompressionMethods.All;
        using var client = new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RefTrace");
        try
        {
            using var response = await client.GetAsync(new Uri(IndexUrl), token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InspectionException("feed-unavailable",
                    $"The .NET release index answered HTTP {((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture)}.", IndexUrl);
            return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new InspectionException("feed-unavailable", "The .NET release index could not be read: " + exception.Message, IndexUrl);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InspectionException("timeout", "The .NET release index did not answer in time.", IndexUrl);
        }
    }

    public static IReadOnlyList<SdkChannel> Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("releases-index", out var channels) && channels.ValueKind == JsonValueKind.Array)
                return channels.EnumerateArray()
                    .Select(channel => (Channel: Text(channel, "channel-version")?.Trim(), Sdk: Text(channel, "latest-sdk")?.Trim()))
                    .Where(channel => !string.IsNullOrEmpty(channel.Channel) && !string.IsNullOrEmpty(channel.Sdk))
                    .Select(channel => new SdkChannel(channel.Channel!, channel.Sdk!)).ToArray();
        }
        catch (JsonException) { }
        throw new InspectionException("invalid-artifact", "The .NET release index has no releases-index list.", IndexUrl);
    }

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
