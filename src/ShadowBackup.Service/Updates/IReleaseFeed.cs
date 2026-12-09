namespace ShadowBackup.Service.Updates;

/// <summary>
/// Where releases are published: this repository's GitHub Releases (<see cref="GitHubReleaseFeed"/>). The update check
/// reads the latest release and its <c>SHA256SUMS</c> through it, and the update download (M4-09) the MSI.
/// </summary>
internal interface IReleaseFeed
{
    /// <summary>The latest published release; <see langword="null"/> when the repository has none.</summary>
    /// <exception cref="ReleaseFeedException">The feed could not be reached, refused the request or answered nonsense.</exception>
    Task<FeedRelease?> LatestReleaseAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Opens one of a release's assets for reading (<see cref="FeedAsset.DownloadUrl"/>). Dispose the result to end the
    /// download.
    /// </summary>
    /// <exception cref="ReleaseFeedException">The asset could not be fetched.</exception>
    Task<FeedDownload> OpenAssetAsync(Uri downloadUrl, CancellationToken cancellationToken);
}

/// <summary>A release as the feed describes it.</summary>
/// <param name="Tag">Its tag ("v1.2.3").</param>
/// <param name="Draft">Whether it is a draft (never offered).</param>
/// <param name="PreRelease">Whether it is marked a pre-release (never offered).</param>
/// <param name="PublishedAt">When it was published; <see langword="null"/> for a draft.</param>
/// <param name="PageUrl">Its page, with its release notes.</param>
/// <param name="Assets">Its files.</param>
internal sealed record FeedRelease(string Tag, bool Draft, bool PreRelease, DateTimeOffset? PublishedAt, Uri? PageUrl, IReadOnlyList<FeedAsset> Assets);

/// <summary>One file of a release.</summary>
internal sealed record FeedAsset(string Name, long Size, Uri DownloadUrl);

/// <summary>An asset being downloaded: its content and, when the feed said, its length.</summary>
internal sealed class FeedDownload(Stream content, long? length, IDisposable? owner = null) : IAsyncDisposable, IDisposable
{
    public Stream Content { get; } = content;

    public long? Length { get; } = length;

    public void Dispose()
    {
        Content.Dispose();
        owner?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await Content.DisposeAsync().ConfigureAwait(false);
        owner?.Dispose();
    }
}

/// <summary>What went wrong with the feed, as the update status reports it.</summary>
internal enum ReleaseFeedFailure
{
    /// <summary>No answer: offline, DNS, a proxy, TLS, a timeout.</summary>
    Unreachable,

    /// <summary>GitHub's rate limit (403 or 429).</summary>
    RateLimited,

    /// <summary>Another HTTP error status.</summary>
    Refused,

    /// <summary>An answer that is not the release JSON expected.</summary>
    Malformed,
}

/// <summary>The feed failed; the check records it and tries again at its next daily slot.</summary>
internal sealed class ReleaseFeedException : Exception
{
    public ReleaseFeedException()
    {
    }

    public ReleaseFeedException(string message)
        : base(message)
    {
    }

    public ReleaseFeedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public ReleaseFeedException(ReleaseFeedFailure failure, string detail, Exception? innerException = null)
        : base(detail, innerException)
    {
        Failure = failure;
        Detail = detail;
    }

    public ReleaseFeedFailure Failure { get; }

    /// <summary>The HTTP status, the network error or what was wrong with the answer, in English.</summary>
    public string Detail { get; } = string.Empty;
}
