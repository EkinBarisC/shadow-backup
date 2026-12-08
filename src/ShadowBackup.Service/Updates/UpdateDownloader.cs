using System.Data.Common;
using System.Security.Cryptography;
using System.Threading.Channels;

using Grpc.Core;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Feed;

namespace ShadowBackup.Service.Updates;

/// <summary>
/// "Update now"'s download (ADR 0017): fetches the offered release's MSI from the <see cref="IReleaseFeed"/> into the
/// Updates folder of the service's state folder, verifies its SHA-256 against the release's <c>SHA256SUMS</c> (as the
/// <see cref="UpdateChecker"/> read it), and keeps only that verified file. The file is written under a temporary name
/// and gets the MSI's own name only once verified, so a file of that name in the folder is a verified download; nobody
/// but the service and administrators can write there, so it cannot be swapped before an elevated msiexec runs it.
/// </summary>
/// <remarks>
/// One download runs at a time: a second caller joins the one in progress, and it stops once every caller has gone.
/// </remarks>
#pragma warning disable CA1001 // Each download disposes itself when it ends (RunAsync); the field only points at the one in progress.
internal sealed partial class UpdateDownloader(
    UpdateChecker checker,
    IReleaseFeed feed,
    ServiceSettings settings,
    ServiceEvents events,
    IHostApplicationLifetime lifetime,
    ILogger<UpdateDownloader> logger)
{
    /// <summary>How much is read before progress is told again.</summary>
    private const int ProgressStep = 256 * 1024;

    private const string PartialExtension = ".partial";

    private readonly Lock _lock = new();
    private Download? _current;
    private long _downloadsEnded;

    /// <summary>How many downloads ended (verified, failed or cancelled); tests wait for it to move.</summary>
    internal long DownloadsEnded => Interlocked.Read(ref _downloadsEnded);

    /// <summary>
    /// Downloads and verifies the offered MSI, or joins the download in progress, telling <paramref name="progress"/> how
    /// far it is; returns the verified file's path. Cancelling <paramref name="cancellationToken"/> leaves the download,
    /// which stops when no caller is left.
    /// </summary>
    /// <exception cref="RpcException">No update is on offer, the download failed, or it did not match its checksum.</exception>
    public async Task<string> DownloadAsync(Func<UpdateDownloadProgress, Task> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var offer = await checker.OfferAsync(cancellationToken).ConfigureAwait(false)
            ?? throw ErrorDetailTrailer.Refusal(
                StatusCode.FailedPrecondition,
                ServiceMessageCodes.UpdateNotAvailable,
                "No newer version of Shadow Backup is on offer. Check for updates first.");

        Download download;
        Channel<UpdateDownloadProgress> told;
        lock (_lock)
        {
            if (_current is null || _current.Offer != offer)
            {
                _current?.Cancel();
                _current = new Download(offer);
                var started = _current;
                started.Completion = Task.Run(() => RunAsync(started), CancellationToken.None);
            }

            download = _current;
            told = download.Join();
        }

        try
        {
            await foreach (var message in told.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await progress(message).ConfigureAwait(false);
            }

            var path = await download.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
            await progress(new UpdateDownloadProgress { Version = offer.Version, BytesReceived = offer.Size, TotalBytes = offer.Size, VerifiedPath = path })
                .ConfigureAwait(false);
            return path;
        }
        finally
        {
            lock (_lock)
            {
                download.Leave(told);
            }
        }
    }

    private async Task<string> RunAsync(Download download)
    {
        using (download)
        {
            return await RunOnceAsync(download).ConfigureAwait(false);
        }
    }

    private async Task<string> RunOnceAsync(Download download)
    {
        var offer = download.Offer;
        var partial = offer.Path + PartialExtension;
        try
        {
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(download.Cancelled, lifetime.ApplicationStopping);
            var cancellationToken = stopping.Token;
            Directory.CreateDirectory(settings.UpdatesDirectory);
            if (File.Exists(offer.Path) && await FileSha256.OfAsync(offer.Path, cancellationToken).ConfigureAwait(false) == offer.Sha256)
            {
                LogAlreadyDownloaded(logger, offer.Version, offer.Path);
                return offer.Path;
            }

            download.Tell(0);
            LogDownloadStarted(logger, offer.Version, offer.Url);
            string hash;
            try
            {
                hash = await FetchAsync(download, partial, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ReleaseFeedException or IOException or HttpRequestException)
            {
                var detail = ex is ReleaseFeedException feedFailure ? feedFailure.Detail : ex.Message;
                LogDownloadFailed(logger, offer.Version, detail);
                throw ErrorDetailTrailer.Refusal(
                    StatusCode.Unavailable,
                    ServiceMessageCodes.UpdateDownloadFailed,
                    $"The update could not be downloaded: {detail}",
                    detail);
            }

            if (hash != offer.Sha256)
            {
                throw ChecksumMismatch(offer, $"SHA-256 {hash}");
            }

            File.Move(partial, offer.Path, overwrite: true);
            DeleteOthers(offer.Path);
            LogDownloadVerified(logger, offer.Version, offer.Path);
            return offer.Path;
        }
        finally
        {
            TryDelete(partial);
            lock (_lock)
            {
                if (_current == download)
                {
                    _current = null;
                }
            }

            download.Complete();
            Interlocked.Increment(ref _downloadsEnded);
            _ = TellStatusAsync();
        }
    }

    /// <summary>The refusal for a download that is not the release's MSI (<paramref name="actual"/> says what it was instead).</summary>
    private RpcException ChecksumMismatch(UpdateChecker.OfferedDownload offer, string actual)
    {
        LogChecksumMismatch(logger, offer.AssetName, actual, offer.Sha256);
        return ErrorDetailTrailer.Refusal(
            StatusCode.FailedPrecondition,
            ServiceMessageCodes.UpdateChecksumMismatch,
            $"The downloaded {offer.AssetName} does not match the checksum its release publishes, so it was deleted. Nothing was installed.",
            offer.AssetName);
    }

    /// <summary>
    /// Downloads the MSI to <paramref name="partial"/>, telling progress; returns its SHA-256 (lowercase hex).
    /// </summary>
    /// <exception cref="RpcException">The feed sent more than the release's size: not its MSI.</exception>
    private async Task<string> FetchAsync(Download download, string partial, CancellationToken cancellationToken)
    {
        var offer = download.Offer;
        await using var source = await feed.OpenAssetAsync(offer.Url, cancellationToken).ConfigureAwait(false);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
        await using (target.ConfigureAwait(false))
        {
            var buffer = new byte[81920];
            long received = 0;
            long told = 0;
            int read;
            while ((read = await source.Content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                received += read;

                // More than the release says: not its MSI (and never a disk filled by a feed that does not stop).
                if (received > offer.Size)
                {
                    throw ChecksumMismatch(offer, $"more than {offer.Size} bytes");
                }

                sha256.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                if (received - told >= ProgressStep)
                {
                    told = received;
                    download.Tell(received);
                }
            }
        }

        return Convert.ToHexStringLower(sha256.GetHashAndReset());
    }

    /// <summary>Deletes every other MSI (older verified downloads, unfinished ones); msiexec's logs stay.</summary>
    private void DeleteOthers(string keep)
    {
        var others = Directory.EnumerateFiles(settings.UpdatesDirectory).Where(path =>
            !string.Equals(path, keep, StringComparison.OrdinalIgnoreCase)
            && (path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) || path.EndsWith(PartialExtension, StringComparison.OrdinalIgnoreCase)));
        foreach (var path in others)
        {
            TryDelete(path);
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogNotDeleted(logger, path, ex.Message);
        }
    }

    /// <summary>Tells the clients the status, which now has (or no longer has) a verified download.</summary>
    private async Task TellStatusAsync()
    {
        try
        {
            events.UpdateStatusChanged(await checker.StatusAsync(lifetime.ApplicationStopping).ConfigureAwait(false));
        }
        // Only telling the clients (they read the status again when they need it), so the service stopping or the
        // state database failing to answer is logged, not thrown.
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or DbException or InvalidOperationException)
        {
            LogStatusNotTold(logger, ex.Message);
        }
    }

    /// <summary>One download, and the callers following it (each with its own channel of progress).</summary>
    private sealed class Download(UpdateChecker.OfferedDownload offer) : IDisposable
    {
        private readonly CancellationTokenSource _cancel = new();
        private readonly List<Channel<UpdateDownloadProgress>> _callers = [];
        private UpdateDownloadProgress? _last;
        private bool _done;

        public UpdateChecker.OfferedDownload Offer { get; } = offer;

        public Task<string> Completion { get; set; } = Task.FromResult(string.Empty);

        public CancellationToken Cancelled => _cancel.Token;

        /// <summary>
        /// A new caller: its channel starts with the last progress told. The downloader calls it under its own lock, so
        /// that a download it just found is not replaced meanwhile; the callers' list has its own lock, as progress is
        /// told from the download's task.
        /// </summary>
        public Channel<UpdateDownloadProgress> Join()
        {
            var channel = Channel.CreateBounded<UpdateDownloadProgress>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
            lock (_callers)
            {
                if (_last is not null)
                {
                    channel.Writer.TryWrite(_last);
                }

                if (_done)
                {
                    channel.Writer.TryComplete();
                }
                else
                {
                    _callers.Add(channel);
                }
            }

            return channel;
        }

        /// <summary>A caller left; the download stops when it was the last (the callers' list has its own lock, as in <see cref="Join"/>).</summary>
        public void Leave(Channel<UpdateDownloadProgress> channel)
        {
            lock (_callers)
            {
                _callers.Remove(channel);
                if (_callers.Count > 0 || _done)
                {
                    return;
                }
            }

            Cancel();
        }

        /// <summary>Stops the download, unless it has ended.</summary>
        public void Cancel()
        {
            lock (_callers)
            {
                if (!_done)
                {
                    _cancel.Cancel();
                }
            }
        }

        public void Dispose() => _cancel.Dispose();

        public void Tell(long received)
        {
            var message = new UpdateDownloadProgress { Version = Offer.Version, BytesReceived = received, TotalBytes = Offer.Size };
            lock (_callers)
            {
                _last = message;
                foreach (var caller in _callers)
                {
                    caller.Writer.TryWrite(message);
                }
            }
        }

        public void Complete()
        {
            lock (_callers)
            {
                _done = true;
                foreach (var caller in _callers)
                {
                    caller.Writer.TryComplete();
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Downloading update {Version} from {Url}")]
    private static partial void LogDownloadStarted(ILogger logger, string version, Uri url);

    [LoggerMessage(Level = LogLevel.Information, Message = "Update {Version} downloaded and verified: {Path}")]
    private static partial void LogDownloadVerified(ILogger logger, string version, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Update {Version} was already downloaded and verified: {Path}")]
    private static partial void LogAlreadyDownloaded(ILogger logger, string version, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Update {Version} could not be downloaded: {Detail}")]
    private static partial void LogDownloadFailed(ILogger logger, string version, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "The downloaded {Asset} has SHA-256 {Actual}, not the {Expected} its release publishes; it was deleted")]
    private static partial void LogChecksumMismatch(ILogger logger, string asset, string actual, string expected);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete {Path} from the Updates folder: {Reason}")]
    private static partial void LogNotDeleted(ILogger logger, string path, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not tell the clients the update status after a download: {Reason}")]
    private static partial void LogStatusNotTold(ILogger logger, string reason);
}
#pragma warning restore CA1001
