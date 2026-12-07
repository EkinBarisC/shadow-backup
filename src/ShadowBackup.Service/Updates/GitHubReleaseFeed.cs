using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ShadowBackup.Service.Updates;

/// <summary>
/// <see cref="IReleaseFeed"/> on the GitHub Releases API of this repository (<see cref="ServiceSettings.ReleaseFeedUrl"/>),
/// over HTTPS through the machine's WinHTTP proxy (the proxy a LocalSystem service is configured with, <c>netsh winhttp</c>).
/// Every request carries only <c>User-Agent: ShadowBackup/&lt;version&gt;</c> and an <c>Accept</c> header: no
/// identifiers, no host name, no cookies, no credentials.
/// </summary>
internal sealed class GitHubReleaseFeed : IReleaseFeed, IDisposable
{
    /// <summary>The media type of the GitHub REST API.</summary>
    public const string ApiMediaType = "application/vnd.github+json";

    /// <summary>How long a request may take until its answer's headers arrive.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly Uri _baseUrl;
    private readonly string _userAgent;

    public GitHubReleaseFeed(ServiceSettings settings, RunningRelease running)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(running);
        var url = settings.ReleaseFeedUrl.EndsWith('/') ? settings.ReleaseFeedUrl : settings.ReleaseFeedUrl + "/";
        _baseUrl = new Uri(url, UriKind.Absolute);
        _userAgent = $"ShadowBackup/{running.Version}";
        var handler = new WinHttpHandler
        {
            WindowsProxyUsePolicy = WindowsProxyUsePolicy.UseWinHttpProxy,
            CookieUsePolicy = CookieUsePolicy.IgnoreCookies,
            AutomaticRedirection = true,
            AutomaticDecompression = DecompressionMethods.None,
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<FeedRelease?> LatestReleaseAsync(CancellationToken cancellationToken)
    {
        RequireSecure(_baseUrl);
        using var response = await SendAsync(new Uri(_baseUrl, "releases/latest"), ApiMediaType, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // GitHub's answer for a repository without a published release.
            return null;
        }

        ThrowUnlessSuccess(response);
        try
        {
            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            return ParseRelease(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException or UriFormatException)
        {
            throw new ReleaseFeedException(ReleaseFeedFailure.Malformed, $"The release feed's answer is not a release: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new ReleaseFeedException(ReleaseFeedFailure.Unreachable, ex.Message, ex);
        }
    }

    public async Task<FeedDownload> OpenAssetAsync(Uri downloadUrl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(downloadUrl);
        RequireSecure(downloadUrl);
        var response = await SendAsync(downloadUrl, "application/octet-stream", cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowUnlessSuccess(response);
            var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new FeedDownload(content, response.Content.Headers.ContentLength, response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public void Dispose() => _http.Dispose();

    /// <summary>Only HTTPS leaves the PC; plain HTTP is allowed to this PC's loopback only (the tests' fake feed).</summary>
    private static void RequireSecure(Uri url)
    {
        if (url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp && url.IsLoopback))
        {
            throw new ReleaseFeedException(ReleaseFeedFailure.Refused, $"The release feed must be reached over HTTPS, not {url.Scheme}.");
        }
    }

    private static void ThrowUnlessSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var status = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
        throw response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
            ? new ReleaseFeedException(ReleaseFeedFailure.RateLimited, $"HTTP {status}")
            : new ReleaseFeedException(ReleaseFeedFailure.Refused, $"HTTP {status}");
    }

    private static FeedRelease ParseRelease(JsonElement release)
    {
        var assets = new List<FeedAsset>();
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            assets.Add(new FeedAsset(
                asset.GetProperty("name").GetString() ?? throw new FormatException("An asset has no name."),
                asset.GetProperty("size").GetInt64(),
                new Uri(asset.GetProperty("browser_download_url").GetString() ?? throw new FormatException("An asset has no download URL."), UriKind.Absolute)));
        }

        return new FeedRelease(
            release.GetProperty("tag_name").GetString() ?? throw new FormatException("The release has no tag."),
            release.TryGetProperty("draft", out var draft) && draft.GetBoolean(),
            release.TryGetProperty("prerelease", out var preRelease) && preRelease.GetBoolean(),
            release.TryGetProperty("published_at", out var published) && published.ValueKind == JsonValueKind.String
                ? DateTimeOffset.Parse(published.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
                : null,
            release.TryGetProperty("html_url", out var page) && page.GetString() is { Length: > 0 } pageUrl ? new Uri(pageUrl, UriKind.Absolute) : null,
            assets);
    }

    private async Task<HttpResponseMessage> SendAsync(Uri url, string accept, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.Clear();
        request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ReleaseFeedException(ReleaseFeedFailure.Unreachable, $"No answer within {RequestTimeout.TotalSeconds:0} seconds.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new ReleaseFeedException(ReleaseFeedFailure.Unreachable, ex.Message, ex);
        }
    }
}
