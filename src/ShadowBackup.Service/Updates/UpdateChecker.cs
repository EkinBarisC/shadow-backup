using System.Data.Common;
using System.Globalization;
using System.Text;

using Google.Protobuf.WellKnownTypes;

using Grpc.Core;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Feed;
using ShadowBackup.Service.State;
using ShadowBackup.Windows;

namespace ShadowBackup.Service.Updates;

/// <summary>
/// The Update check (ADR 0017): asks the <see cref="IReleaseFeed"/> for the latest release a few minutes after the
/// service starts and then once a day, on the scheduler's clock (<see cref="Scheduling.PlanScheduler"/> calls
/// <see cref="StartIfDue"/> on each pass), at background priority. It offers a release only when it is stable, newer than
/// the running version, and has an MSI for the service's architecture with a <c>SHA256SUMS</c> line. A failed check
/// keeps what was found before, records the error and is tried again at the next daily slot, never sooner. The outcome is
/// kept in the state database and told to clients through the event feed: <c>update_available</c> once per newly found
/// version, <c>update_status_changed</c> on every change.
/// </summary>
/// <remarks>
/// While an administrator has turned checking off (<see cref="SettingFlag.UpdateCheckEnabled"/>), it makes no request at
/// all. Any member may ask for a check now: at most one runs at a time (a second caller joins it) and at most one
/// starts a minute. Turning checking off ends a check in progress, and nothing of it is kept: a check saves its result
/// only while no change of the switch is being saved.
/// </remarks>
#pragma warning disable CA1001 // _saving never hands out a wait handle (nothing to dispose); each check disposes its own token source.
internal sealed partial class UpdateChecker(
    IServiceScopeFactory scopes,
    IReleaseFeed feed,
    RunningRelease running,
    ServiceSettings settings,
    ServiceEvents events,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<UpdateChecker> logger)
{
    /// <summary>The time between two scheduled checks.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    /// <summary>The earliest the first check runs after the service started.</summary>
    public static readonly TimeSpan FirstCheckEarliest = TimeSpan.FromMinutes(2);

    /// <summary>The latest the first check runs after the service started.</summary>
    public static readonly TimeSpan FirstCheckLatest = TimeSpan.FromMinutes(5);

    /// <summary>How long after a "Check now" the next one is refused.</summary>
    public static readonly TimeSpan CheckNowSpacing = TimeSpan.FromMinutes(1);

    /// <summary>The largest <c>SHA256SUMS</c> read; a release lists a handful of files.</summary>
    private const int MaxChecksumsLength = 1024 * 1024;

    private const string ChecksumsName = "SHA256SUMS";

    private readonly Lock _lock = new();

    /// <summary>Held while the switch changes, and while a check reads it a last time and saves its result.</summary>
    private readonly SemaphoreSlim _saving = new(1, 1);
    private Task? _inFlight;
    private CancellationTokenSource? _inFlightCancel;
    private long? _lastCheckNowAt;
    private DateTimeOffset? _nextDueAt;
    private VerifiedFile? _verified;
    private long _checksEnded;

    /// <summary>How many checks ended (with or without a request); tests wait for it to move.</summary>
    internal long ChecksEnded => Interlocked.Read(ref _checksEnded);

    /// <summary>Whether a check is in progress; tests wait for it to end before moving the clock on.</summary>
    internal bool AnyRunning
    {
        get
        {
            lock (_lock)
            {
                return _inFlight is not null;
            }
        }
    }

    /// <summary>
    /// Starts the scheduled check when its slot came, unless checking is off; returns when the next slot is. The first
    /// slot is a few minutes (at random) after the first call, then one every <see cref="Interval"/>.
    /// </summary>
    public DateTimeOffset StartIfDue(DateTimeOffset now)
    {
        lock (_lock)
        {
            // A whole number of seconds, so the slot stays on the clock's second boundaries (timers round below that).
            _nextDueAt ??= now + FirstCheckEarliest
                + TimeSpan.FromSeconds(Random.Shared.Next((int)(FirstCheckLatest - FirstCheckEarliest).TotalSeconds + 1));
            if (now < _nextDueAt)
            {
                return _nextDueAt.Value;
            }

            // A slot missed while the PC slept or was off is caught up once; the slots stay on the same time of day.
            while (_nextDueAt <= now)
            {
                _nextDueAt += Interval;
            }

            StartLocked(background: true);
            return _nextDueAt.Value;
        }
    }

    /// <summary>The status as clients see it (<c>Updates.GetStatus</c>).</summary>
    public async Task<UpdateStatus> StatusAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
        return await StatusAsync(db, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Checks now and returns the status after it; joins a check in progress.</summary>
    /// <exception cref="RpcException">Checking is off, or the last "Check now" was less than a minute ago.</exception>
    public async Task<UpdateStatus> CheckNowAsync(CancellationToken cancellationToken)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            if (!await IsEnabledAsync(scope.ServiceProvider.GetRequiredService<StateDbContext>(), cancellationToken).ConfigureAwait(false))
            {
                throw ErrorDetailTrailer.Refusal(
                    StatusCode.FailedPrecondition,
                    ServiceMessageCodes.UpdateCheckDisabled,
                    "The update check is turned off. An administrator can turn it on in Settings or with 'shadow-backup service update-check on'.");
            }
        }

        Task check;
        lock (_lock)
        {
            if (_inFlight is { } current)
            {
                check = current;
            }
            else if (_lastCheckNowAt is { } last && time.GetElapsedTime(last) < CheckNowSpacing)
            {
                throw ErrorDetailTrailer.Refusal(
                    StatusCode.ResourceExhausted,
                    ServiceMessageCodes.UpdateCheckTooSoon,
                    "The service checked for updates less than a minute ago. Try again in a minute.");
            }
            else
            {
                _lastCheckNowAt = time.GetTimestamp();
                check = StartLocked(background: false);
            }
        }

        await check.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await StatusAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Turns checking on or off for the whole PC (<c>Updates.SetEnabled</c>, administrators only). Off forgets the last
    /// result, so nothing stale is shown; on checks again at the next daily slot.
    /// </summary>
    public async Task<UpdateStatus> SetEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        Task? ending = null;
        await _saving.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SaveEnabledAsync(enabled, cancellationToken).ConfigureAwait(false);
            if (!enabled)
            {
                CancellationTokenSource? cancel;
                lock (_lock)
                {
                    cancel = _inFlightCancel;
                    ending = _inFlight;
                }

                try
                {
                    cancel?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The check ended meanwhile.
                }
            }
        }
        finally
        {
            _saving.Release();
        }

        // The check that was turned off has ended (it saves nothing), so the status told is the one without it.
        if (ending is not null)
        {
            await ending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var scope = scopes.CreateAsyncScope();
        var status = await StatusAsync(scope.ServiceProvider.GetRequiredService<StateDbContext>(), cancellationToken).ConfigureAwait(false);
        events.UpdateStatusChanged(status);
        return status;
    }

    private async Task SaveEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
        SettingFlag.UpdateCheckEnabled.Set(db, enabled);
        if (!enabled && await db.UpdateCheck.FindAsync([UpdateCheckRecord.SingleId], cancellationToken).ConfigureAwait(false) is { } record)
        {
            Forget(record);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        LogEnabledChanged(logger, enabled ? "on" : "off");
    }

    /// <summary>The last result, forgotten; which version clients were told about is kept, so it is not told twice.</summary>
    private static void Forget(UpdateCheckRecord record)
    {
        record.LastCheckedAt = null;
        record.Failure = null;
        record.Offer = null;
    }

    private static Task<bool> IsEnabledAsync(StateDbContext db, CancellationToken cancellationToken) =>
        SettingFlag.UpdateCheckEnabled.ReadAsync(db, cancellationToken);

    private async Task<UpdateStatus> StatusAsync(StateDbContext db, CancellationToken cancellationToken)
    {
        var enabled = await IsEnabledAsync(db, cancellationToken).ConfigureAwait(false);
        var record = await RecordAsync(db, cancellationToken).ConfigureAwait(false);
        var status = new UpdateStatus { RunningVersion = running.Version.ToString(), Enabled = enabled };
        lock (_lock)
        {
            status.Checking = _inFlight is not null;
        }

        if (record is null)
        {
            return status;
        }

        if (record.LastCheckedAt is { } checkedAt)
        {
            status.LastCheckedAt = Timestamp.FromDateTimeOffset(checkedAt);
        }

        if (record.Failure is { } failure)
        {
            status.LastError = failure.Error;
            status.LastErrorCode = failure.Code;
            status.LastErrorArgs.AddRange(failure.Args);
        }

        if (record.Offer is { } offer)
        {
            status.Available = new AvailableRelease
            {
                Version = offer.Version.ToString(),
                PublishedAt = offer.PublishedAt is { } published ? Timestamp.FromDateTimeOffset(published) : null,
                ReleaseNotesUrl = offer.ReleaseNotesUrl?.ToString() ?? string.Empty,
                AssetName = offer.AssetName,
                AssetSize = offer.AssetSize,
            };
            if (await DownloadedPathAsync(offer, cancellationToken).ConfigureAwait(false) is { } downloaded)
            {
                status.DownloadedPath = downloaded;
            }
        }

        return status;
    }

    /// <summary>
    /// The release on offer, for "Update now" to download; <see langword="null"/> when none is (or checking is off).
    /// </summary>
    public async Task<OfferedDownload?> OfferAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
        if (!await IsEnabledAsync(db, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var record = await RecordAsync(db, cancellationToken).ConfigureAwait(false);
        return record?.Offer is { } offer
            ? new OfferedDownload(offer.Version.ToString(), offer.AssetName, offer.AssetSize, offer.AssetUrl, offer.AssetSha256, DownloadPath(offer.AssetName))
            : null;
    }

    /// <summary>Where a verified download of the MSI <paramref name="assetName"/> is kept (its own name, in the Updates folder).</summary>
    private string DownloadPath(string assetName) => Path.Join(settings.UpdatesDirectory, Path.GetFileName(assetName));

    /// <summary>
    /// The offered MSI's path when "Update now" downloaded it and it still matches its SHA-256: only a verified download
    /// has its own name in the Updates folder, which only the service and administrators can write to, and its hash is
    /// checked again (once per change of the file) before it is reported.
    /// </summary>
    private async Task<string?> DownloadedPathAsync(ReleaseOffer offer, CancellationToken cancellationToken)
    {
        if (offer.AssetName.Length == 0)
        {
            return null;
        }

        var sha256 = offer.AssetSha256;
        var file = new FileInfo(DownloadPath(offer.AssetName));
        if (!file.Exists || file.Length != offer.AssetSize)
        {
            return null;
        }

        var seen = new VerifiedFile(file.FullName, file.Length, file.LastWriteTimeUtc, sha256);
        lock (_lock)
        {
            if (seen == _verified)
            {
                return file.FullName;
            }
        }

        try
        {
            if (await FileSha256.OfAsync(file.FullName, cancellationToken).ConfigureAwait(false) != sha256)
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        lock (_lock)
        {
            _verified = seen;
        }

        return file.FullName;
    }

    /// <summary>The saved outcome, with an offer the running version has reached (the update was installed) dropped.</summary>
    private async Task<UpdateCheckRecord?> RecordAsync(StateDbContext db, CancellationToken cancellationToken)
    {
        var record = await db.UpdateCheck.FindAsync([UpdateCheckRecord.SingleId], cancellationToken).ConfigureAwait(false);
        if (record?.AvailableVersion is not null && !(record.Offer?.Version > running.Version))
        {
            record.Offer = null;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return record;
    }

    /// <summary>Starts a check in the background (under <see cref="_lock"/>, with none in flight); it ends on its own.</summary>
    private Task StartLocked(bool background)
    {
        if (_inFlight is { } current)
        {
            return current;
        }

        var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        var check = Task.Run(() => CheckAsync(background, cancel), CancellationToken.None);
        _inFlight = check;
        _inFlightCancel = cancel;
        return check;
    }

    private async Task CheckAsync(bool background, CancellationTokenSource cancel)
    {
        using (cancel)
        {
            await CheckOnceAsync(background, cancel).ConfigureAwait(false);
        }
    }

    private async Task CheckOnceAsync(bool background, CancellationTokenSource cancel)
    {
        var cancellationToken = cancel.Token;
        if (background)
        {
            BackgroundMode.EnterForCurrentFlow();
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
            if (!await IsEnabledAsync(db, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            events.UpdateStatusChanged(await StatusAsync(db, cancellationToken).ConfigureAwait(false));
            ReleaseOffer? offer = null;
            ReleaseFeedException? failure = null;
            try
            {
                offer = await FindOfferAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ReleaseFeedException ex)
            {
                failure = ex;
                LogCheckFailed(logger, ex.Failure, ex.Detail);
            }

            // Turned off meanwhile (or while it saves): nothing of this check is kept.
            string? announce;
            await _saving.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!await IsEnabledAsync(db, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                announce = await SaveResultAsync(db, offer, failure, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _saving.Release();
            }

            var status = await StatusAsync(db, cancellationToken).ConfigureAwait(false);
            status.Checking = false;
            if (announce is not null)
            {
                LogUpdateAvailable(logger, announce, running.Version);
                if (status.Available is { } release)
                {
                    events.UpdateAvailable(release);
                }
            }

            events.UpdateStatusChanged(status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The service stops (the next start checks again), or checking was turned off.
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException or InvalidOperationException or HttpRequestException or IOException)
        {
            // A check that fails unexpectedly must not take the service down; the next slot tries again.
            LogCheckCrashed(logger, ex);
        }
        finally
        {
            lock (_lock)
            {
                if (_inFlightCancel == cancel)
                {
                    _inFlight = null;
                    _inFlightCancel = null;
                }
            }

            Interlocked.Increment(ref _checksEnded);
        }
    }

    /// <summary>Saves what the check found; returns the version to tell clients about, if it is newly found.</summary>
    private async Task<string?> SaveResultAsync(StateDbContext db, ReleaseOffer? offer, ReleaseFeedException? failure, CancellationToken cancellationToken)
    {
        string? announce = null;

        var record = await RecordAsync(db, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            record = new UpdateCheckRecord();
            db.UpdateCheck.Add(record);
        }

        record.LastCheckedAt = time.GetUtcNow();
        if (failure is null)
        {
            record.Failure = null;
            if (offer is not null && !(record.Offer?.Version > offer.Version))
            {
                record.Offer = offer;
            }
        }
        else
        {
            record.Failure = Describe(failure);
        }

        if (record.Offer?.Version is { } available && available > record.Announced)
        {
            record.Announced = available;
            announce = available.ToString();
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return announce;
    }

    /// <summary>The latest release, if it is one to offer.</summary>
    private async Task<ReleaseOffer?> FindOfferAsync(CancellationToken cancellationToken)
    {
        var release = await feed.LatestReleaseAsync(cancellationToken).ConfigureAwait(false);
        if (release is null)
        {
            LogNoRelease(logger);
            return null;
        }

        if (release.Draft || release.PreRelease || !SemanticVersion.TryParse(release.Tag, out var version) || !version.IsStable)
        {
            LogNotStable(logger, release.Tag);
            return null;
        }

        if (version <= running.Version)
        {
            LogUpToDate(logger, version, running.Version);
            return null;
        }

        var msiName = running.MsiName(version);
        var msi = release.Assets.FirstOrDefault(asset => string.Equals(asset.Name, msiName, StringComparison.OrdinalIgnoreCase));
        var sums = release.Assets.FirstOrDefault(asset => string.Equals(asset.Name, ChecksumsName, StringComparison.OrdinalIgnoreCase));
        if (msi is null || sums is null)
        {
            LogAssetMissing(logger, release.Tag, msi is null ? msiName : ChecksumsName);
            return null;
        }

        var hash = ChecksumOf(await ReadChecksumsAsync(sums, cancellationToken).ConfigureAwait(false), msi.Name);
        if (hash is null)
        {
            LogChecksumMissing(logger, release.Tag, msi.Name);
            return null;
        }

        return new ReleaseOffer(version, release.PublishedAt, release.PageUrl, msi.Name, msi.Size, msi.DownloadUrl, hash);
    }

    private async Task<string> ReadChecksumsAsync(FeedAsset sums, CancellationToken cancellationToken)
    {
        await using var download = await feed.OpenAssetAsync(sums.DownloadUrl, cancellationToken).ConfigureAwait(false);
        var buffer = new byte[MaxChecksumsLength];
        var length = 0;
        try
        {
            int read;
            while ((read = await download.Content.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false)) > 0)
            {
                length += read;
                if (length == buffer.Length)
                {
                    throw new ReleaseFeedException(ReleaseFeedFailure.Malformed, $"{ChecksumsName} is larger than {MaxChecksumsLength} bytes.");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new ReleaseFeedException(ReleaseFeedFailure.Unreachable, ex.Message, ex);
        }

        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    /// <summary>
    /// The SHA-256 (lowercase hex) <paramref name="checksums"/> lists for <paramref name="fileName"/>, in <c>sha256sum</c>'s
    /// format ("&lt;hash&gt;  &lt;name&gt;", or "&lt;hash&gt; *&lt;name&gt;"); <see langword="null"/> when it lists none.
    /// </summary>
    internal static string? ChecksumOf(string checksums, string fileName)
    {
        const int HashLength = 64;
        foreach (var text in checksums.Split('\n').Select(line => line.Trim()).Where(text => text.IndexOfAny([' ', '\t']) == HashLength))
        {
            var hash = text[..HashLength];
            var name = text[HashLength..].TrimStart(' ', '\t').TrimStart('*');
            if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase) && hash.All(char.IsAsciiHexDigit))
            {
                return hash.ToLowerInvariant();
            }
        }

        return null;
    }

    private static UpdateCheckFailure Describe(ReleaseFeedException failure) => failure.Failure switch
    {
        ReleaseFeedFailure.RateLimited => new(
            $"GitHub refused the update check for now ({failure.Detail}, its rate limit). It is tried again tomorrow.",
            ServiceMessageCodes.UpdateFeedRateLimited,
            [failure.Detail]),
        ReleaseFeedFailure.Refused => new($"GitHub refused the update check ({failure.Detail}).", ServiceMessageCodes.UpdateFeedRefused, [failure.Detail]),
        ReleaseFeedFailure.Malformed => new(
            $"GitHub's answer to the update check could not be read: {failure.Detail}", ServiceMessageCodes.UpdateFeedMalformed, [failure.Detail]),
        _ => new($"The update check could not reach GitHub: {failure.Detail}", ServiceMessageCodes.UpdateFeedUnreachable, [failure.Detail]),
    };

    /// <summary>A release on offer as "Update now" downloads it.</summary>
    /// <param name="Version">Its version.</param>
    /// <param name="AssetName">Its MSI's name.</param>
    /// <param name="Size">The MSI's size in bytes.</param>
    /// <param name="Url">Where the feed serves the MSI.</param>
    /// <param name="Sha256">The MSI's SHA-256 its <c>SHA256SUMS</c> lists, in lowercase hex.</param>
    /// <param name="Path">Where the verified MSI is kept.</param>
    internal sealed record OfferedDownload(string Version, string AssetName, long Size, Uri Url, string Sha256, string Path);

    /// <summary>A file in the Updates folder as it was when its hash matched <paramref name="Sha256"/>.</summary>
    private sealed record VerifiedFile(string Path, long Length, DateTime LastWriteUtc, string Sha256);

    [LoggerMessage(Level = LogLevel.Information, Message = "Update check: version {Version} is available (running {RunningVersion})")]
    private static partial void LogUpdateAvailable(ILogger logger, string version, SemanticVersion runningVersion);

    [LoggerMessage(Level = LogLevel.Information, Message = "Update check: the latest release {Version} is not newer than the running {RunningVersion}")]
    private static partial void LogUpToDate(ILogger logger, SemanticVersion version, SemanticVersion runningVersion);

    [LoggerMessage(Level = LogLevel.Information, Message = "Update check: the repository has no published release")]
    private static partial void LogNoRelease(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Update check: release {Tag} is not offered: it is a draft or a pre-release")]
    private static partial void LogNotStable(ILogger logger, string tag);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Update check: release {Tag} is not offered: it has no {Asset}")]
    private static partial void LogAssetMissing(ILogger logger, string tag, string asset);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Update check: release {Tag} is not offered: its SHA256SUMS does not list {Asset}")]
    private static partial void LogChecksumMissing(ILogger logger, string tag, string asset);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Update check failed ({Failure}): {Detail}. It is tried again at the next daily check")]
    private static partial void LogCheckFailed(ILogger logger, ReleaseFeedFailure failure, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "Update check failed unexpectedly; it is tried again at the next daily check")]
    private static partial void LogCheckCrashed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "The update check was turned {Enabled}")]
    private static partial void LogEnabledChanged(ILogger logger, string enabled);
}
#pragma warning restore CA1001
