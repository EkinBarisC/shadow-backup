using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// A local stand-in for this repository's GitHub Releases, driven by the test: it serves the latest release's JSON (as
/// <c>GET /repos/{owner}/{repo}/releases/latest</c> does), and each release's assets (the MSIs' bytes and
/// <c>SHA256SUMS</c>) at the release's download URLs, over plain HTTP on 127.0.0.1. It records every request it received
/// with its headers. A test can make it answer with an error status or malformed JSON, or stop it (unreachable).
/// </summary>
internal sealed class FakeGitHubReleases : IAsyncDisposable
{
    private const string RepositoryPath = "/repos/owner/shadow-backup/";

    private readonly Lock _lock = new();
    private readonly List<RecordedRequest> _requests = [];
    private readonly WebApplication _app;
    private FakeRelease? _latest;
    private HttpStatusCode? _failWith;
    private string? _malformedBody;
    private TaskCompletionSource? _hold;
    private int _holdAfter;
    private TaskCompletionSource? _holdLatest;

    private FakeGitHubReleases(WebApplication app) => _app = app;

    /// <summary>The API base URL the service is pointed at (<c>ServiceSettings.ReleaseFeedUrl</c>).</summary>
    public Uri BaseUrl { get; private set; } = null!;

    /// <summary>The service setting that points the service at this feed, for <see cref="ServiceTestHost.StartAsync(string[])"/>.</summary>
    public string Setting => $"{ServiceSettings.SectionName}:{nameof(ServiceSettings.ReleaseFeedUrl)}={BaseUrl}";

    /// <summary>Every request received so far, oldest first.</summary>
    public IReadOnlyList<RecordedRequest> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Starts serving on a free port of 127.0.0.1, with no release published.</summary>
    public static async Task<FakeGitHubReleases> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var fake = new FakeGitHubReleases(app);
        app.Run(fake.HandleAsync);
        await app.StartAsync(TestContext.Current.CancellationToken);
        fake.BaseUrl = new Uri(new Uri(app.Urls.Single()), RepositoryPath);
        return fake;
    }

    /// <summary>A free loopback URL nothing listens on: an unreachable feed.</summary>
    public static string UnreachableSetting()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return $"{ServiceSettings.SectionName}:{nameof(ServiceSettings.ReleaseFeedUrl)}=http://127.0.0.1:{port}{RepositoryPath}";
    }

    /// <summary>Makes <paramref name="release"/> the latest release, answered normally from now on.</summary>
    public void Publish(FakeRelease release)
    {
        lock (_lock)
        {
            _latest = release;
            _failWith = null;
            _malformedBody = null;
        }
    }

    /// <summary>Answers the latest-release request with <paramref name="status"/> (403 and 429 are GitHub's rate limit).</summary>
    public void FailWith(HttpStatusCode status)
    {
        lock (_lock)
        {
            _failWith = status;
        }
    }

    /// <summary>Answers the latest-release request with 200 and <paramref name="body"/>, which is not a release.</summary>
    public void AnswerMalformed(string body = "{\"message\": \"not a release\"")
    {
        lock (_lock)
        {
            _malformedBody = body;
        }
    }

    /// <summary>Answers normally again.</summary>
    public void Recover()
    {
        lock (_lock)
        {
            _failWith = null;
            _malformedBody = null;
        }
    }

    /// <summary>The requests for the latest release received so far.</summary>
    public int LatestReleaseRequests => Requests.Count(r => r.Path.EndsWith("/releases/latest", StringComparison.Ordinal));

    /// <summary>The requests for an MSI received so far.</summary>
    public int MsiRequests => Requests.Count(r => r.Path.EndsWith(".msi", StringComparison.Ordinal));

    /// <summary>
    /// From now on an MSI is served up to <paramref name="bytes"/> and then held (a slow connection) until
    /// <see cref="ReleaseDownloads"/>.
    /// </summary>
    public void HoldDownloadsAfter(int bytes)
    {
        lock (_lock)
        {
            _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _holdAfter = bytes;
        }
    }

    /// <summary>
    /// From now on the latest-release request is received (and counted) but not answered until
    /// <see cref="AnswerLatestRelease"/>, or until the caller gives up.
    /// </summary>
    public void HoldLatestRelease()
    {
        lock (_lock)
        {
            _holdLatest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>Answers the latest-release requests held, and every one at once from now on.</summary>
    public void AnswerLatestRelease()
    {
        lock (_lock)
        {
            _holdLatest?.TrySetResult();
            _holdLatest = null;
        }
    }

    /// <summary>Serves the rest of the MSIs held, and every MSI whole from now on.</summary>
    public void ReleaseDownloads()
    {
        lock (_lock)
        {
            _hold?.TrySetResult();
            _hold = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        ReleaseDownloads();
        AnswerLatestRelease();
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
    }

    /// <summary>The download URL of the asset <paramref name="name"/> of the release tagged <paramref name="tag"/>.</summary>
    public Uri DownloadUrl(string tag, string name) => new(BaseUrl, $"/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(name)}");

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        FakeRelease? latest;
        HttpStatusCode? failWith;
        string? malformed;
        Task? holdLatest;
        lock (_lock)
        {
            _requests.Add(new RecordedRequest(
                request.Method,
                request.Path.Value ?? string.Empty,
                request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
            latest = _latest;
            failWith = _failWith;
            malformed = _malformedBody;
            holdLatest = _holdLatest?.Task;
        }

        var path = request.Path.Value ?? string.Empty;
        if (path == RepositoryPath + "releases/latest")
        {
            if (holdLatest is not null)
            {
                await holdLatest.WaitAsync(context.RequestAborted);
            }

            if (failWith is { } status)
            {
                context.Response.StatusCode = (int)status;
                await context.Response.WriteAsync("{\"message\": \"API rate limit exceeded\"}");
            }
            else if (malformed is not null)
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(malformed);
            }
            else if (latest is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsync("{\"message\": \"Not Found\"}");
            }
            else
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(ReleaseJson(latest));
            }

            return;
        }

        if (latest is not null && path.StartsWith("/download/", StringComparison.Ordinal))
        {
            var parts = path["/download/".Length..].Split('/');
            var name = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
            if (parts.Length == 2 && Uri.UnescapeDataString(parts[0]) == latest.Tag && latest.Served(name) is { } bytes)
            {
                context.Response.ContentType = "application/octet-stream";
                context.Response.ContentLength = bytes.Length;
                Task? hold;
                int heldAfter;
                lock (_lock)
                {
                    hold = name.EndsWith(".msi", StringComparison.Ordinal) ? _hold?.Task : null;
                    heldAfter = Math.Min(_holdAfter, bytes.Length);
                }

                if (hold is not null)
                {
                    await context.Response.Body.WriteAsync(bytes.AsMemory(0, heldAfter), context.RequestAborted);
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                    await hold.WaitAsync(context.RequestAborted);
                    await context.Response.Body.WriteAsync(bytes.AsMemory(heldAfter), context.RequestAborted);
                    return;
                }

                await context.Response.Body.WriteAsync(bytes);
                return;
            }
        }

        context.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    private string ReleaseJson(FakeRelease release) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["tag_name"] = release.Tag,
        ["name"] = release.Tag,
        ["draft"] = release.Draft,
        ["prerelease"] = release.PreRelease,
        ["published_at"] = release.Draft ? null : release.PublishedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        ["html_url"] = ReleasePageUrl(release.Tag),
        ["assets"] = release.AssetNames.Select(name => new Dictionary<string, object>
        {
            ["name"] = name,
            ["size"] = release.Content(name)!.Length,
            ["browser_download_url"] = DownloadUrl(release.Tag, name).ToString(),
        }).ToList(),
    });

    /// <summary>The page the feed gives as a release's release notes.</summary>
    public static string ReleasePageUrl(string tag) => $"https://github.com/owner/shadow-backup/releases/tag/{tag}";
}

/// <summary>One request the fake feed received.</summary>
internal sealed record RecordedRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers);

/// <summary>A release the fake feed publishes: its tag, flags and files.</summary>
internal sealed record FakeRelease(string Tag)
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);

    public bool Draft { get; init; }

    public bool PreRelease { get; init; }

    public DateTimeOffset PublishedAt { get; init; } = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The files, in the order they were added; <c>SHA256SUMS</c> last when it is generated.</summary>
    public IReadOnlyList<string> AssetNames => [.. _files.Keys, .. ChecksumsListed is null ? Array.Empty<string>() : ["SHA256SUMS"]];

    /// <summary>The files <c>SHA256SUMS</c> lists; <see langword="null"/>: the release has no <c>SHA256SUMS</c>.</summary>
    public IReadOnlyList<string>? ChecksumsListed { get; init; } = [];

    /// <summary>
    /// A stable release of <paramref name="version"/> as the release workflow publishes it: an MSI per architecture (of
    /// different sizes, x64 first) and a <c>SHA256SUMS</c> listing them.
    /// </summary>
    public static FakeRelease Stable(string version, params string[] architectures)
    {
        var release = new FakeRelease($"v{version}");
        var size = 3000;
        foreach (var architecture in architectures.Length == 0 ? ["x64", "arm64"] : architectures)
        {
            release.Add(MsiName(version, architecture), size);
            size += 1000;
        }

        return release.ListingAll();
    }

    /// <summary>The MSI's name the release workflow gives it.</summary>
    public static string MsiName(string version, string architecture) => $"ShadowBackup-{version}-{architecture}.msi";

    /// <summary>A file of <paramref name="size"/> random bytes.</summary>
    public FakeRelease Add(string name, int size)
    {
        _files[name] = RandomNumberGenerator.GetBytes(size);
        return this;
    }

    /// <summary>This release with a <c>SHA256SUMS</c> listing every file.</summary>
    public FakeRelease ListingAll() => this with { ChecksumsListed = [.. _files.Keys] };

    /// <summary>The bytes of file <paramref name="name"/> (<c>SHA256SUMS</c> generated); <see langword="null"/> for none.</summary>
    public byte[]? Content(string name)
    {
        if (name == "SHA256SUMS")
        {
            return ChecksumsListed is { } listed
                ? Encoding.UTF8.GetBytes(string.Concat(listed.Select(file => $"{Sha256(file)}  {file}\n")))
                : null;
        }

        return _files.GetValueOrDefault(name);
    }

    /// <summary>Files served with one byte changed, so they no longer match what <c>SHA256SUMS</c> lists (a tampered download).</summary>
    public IReadOnlySet<string> Corrupted { get; init; } = new HashSet<string>();

    /// <summary>What a download of file <paramref name="name"/> gets: its <see cref="Content"/>, changed when it is <see cref="Corrupted"/>.</summary>
    public byte[]? Served(string name)
    {
        var bytes = Content(name);
        if (bytes is null || !Corrupted.Contains(name))
        {
            return bytes;
        }

        var changed = bytes.ToArray();
        changed[changed.Length / 2] ^= 0xFF;
        return changed;
    }

    /// <summary>The SHA-256 of file <paramref name="name"/>, in lowercase hex.</summary>
    public string Sha256(string name) => Convert.ToHexStringLower(SHA256.HashData(_files[name]));
}
