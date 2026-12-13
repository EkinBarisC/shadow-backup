using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.FileSystem;
using ShadowBackup.Service.Feed;
using ShadowBackup.Service.Index;
using ShadowBackup.Service.State;
using ShadowBackup.Storage;
using ShadowBackup.Windows;

using Vss.Net;

using RunTrigger = ShadowBackup.Contracts.RunTrigger;

namespace ShadowBackup.Service.Runs;

/// <summary>
/// The one place runs execute. It records each run in history as it starts and ends (with every warning), fans out
/// its progress to the clients watching it, cancels it on request, and marks runs Interrupted when the service stops
/// in the middle of them, or when it finds them still "running" after a crash.
/// </summary>
/// <remarks>
/// Backups read their sources through one VSS shadow copy set (<see cref="ShadowCopySources"/>) when a
/// <see cref="VssRequester"/> is registered, falling back to live files with a warning; without one they read live
/// files. Orphaned sets of this requester are deleted at startup.
/// </remarks>
internal sealed partial class RunCoordinator(
    IServiceScopeFactory scopes,
    IFileSystemMetadata fileSystem,
    TimeProvider time,
    RunMetrics metrics,
    ServiceEvents events,
    SnapshotIndexer indexer,
    ILogger<RunCoordinator> logger,
    VssRequester? shadowCopies = null) : IHostedService
{
    /// <summary>How often the event feed carries a run's progress at most (about twice a second).</summary>
    internal static readonly TimeSpan FeedProgressInterval = TimeSpan.FromMilliseconds(500);

    private readonly ConcurrentDictionary<Guid, RunHandle> _active = new();
    private readonly ConcurrentDictionary<Guid, FeedProgress> _feedProgress = new();
    private volatile bool _stopping;

    /// <summary>The runs in progress right now.</summary>
    public IReadOnlyCollection<RunHandle> Active => [.. _active.Values];

    /// <summary>The run <paramref name="id"/> if it is in progress.</summary>
    public RunHandle? FindActive(Guid id) => _active.GetValueOrDefault(id);

    /// <summary>
    /// Records a new backup run and starts it in the background. The run belongs to the service from here on: it ends on
    /// its own, by <see cref="RunHandle.Cancel"/>, or when the service stops.
    /// </summary>
    /// <exception cref="ServiceStoppingException">The service is stopping and starts no more runs.</exception>
    public async Task<RunHandle> StartBackupAsync(BackupStart start, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (_stopping)
        {
            throw new ServiceStoppingException();
        }

        var record = new RunRecord
        {
            Id = Guid.NewGuid(),
            Kind = RunKindValue.Backup,
            Status = RunStatusValue.Running,
            Trigger = start.Trigger,
            TriggerDetails = start.TriggerDetails?.Text,
            TriggerDetailsCode = start.TriggerDetails?.Code,
            TriggerDetailsArgs = start.TriggerDetails is { } details ? [.. details.Args] : null,
            OwnerSid = start.Request.OwnerSid ?? throw new ArgumentException("A service run always has an owner.", nameof(start)),
            RepositoryId = start.Repository.Id,
            RepositoryName = start.Repository.Name,
            Sources = [.. start.Request.Sources],
            PlanId = start.Request.Plan?.Id,
            PlanName = start.Request.Plan?.Name,
            StartedAt = time.GetUtcNow(),
        };

        var handle = await RecordStartAsync(record, cancellationToken).ConfigureAwait(false);

        // Not awaited: the run outlives the call that started it. ExecuteBackupAsync never throws.
        _ = Task.Run(() => ExecuteBackupAsync(handle, start), CancellationToken.None);
        return handle;
    }

    /// <summary>
    /// Records a new restore run and starts it in the background, as <see cref="StartBackupAsync"/> does. The restore
    /// writes on <see cref="RestoreStart.Caller"/>'s token for the whole run; the run disposes that token when it ends.
    /// </summary>
    /// <exception cref="ServiceStoppingException">The service is stopping and starts no more runs.</exception>
    public async Task<RunHandle> StartRestoreAsync(RestoreStart start, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (_stopping)
        {
            throw new ServiceStoppingException();
        }

        var record = new RunRecord
        {
            Id = Guid.NewGuid(),
            Kind = RunKindValue.Restore,
            Status = RunStatusValue.Running,
            Trigger = start.Trigger,
            OwnerSid = start.OwnerSid,
            RepositoryId = start.Repository.Id,
            RepositoryName = start.Repository.Name,
            Sources = [.. start.Request.Paths],
            SnapshotId = start.Request.SnapshotId,
            TargetPath = start.Request.TargetPath,
            StartedAt = time.GetUtcNow(),
        };

        var handle = await RecordStartAsync(record, cancellationToken).ConfigureAwait(false);

        // Not awaited, as for a backup. ExecuteRestoreAsync never throws.
        _ = Task.Run(() => ExecuteRestoreAsync(handle, start), CancellationToken.None);
        return handle;
    }

    /// <summary>
    /// Records a new run of another kind (verify, forget, prune, a key change) and starts <paramref name="work"/> in the
    /// background on the opened repository, as <see cref="StartBackupAsync"/> does. A failure to open the repository, and
    /// anything <paramref name="work"/> throws, is recorded as the run's failure.
    /// </summary>
    /// <exception cref="ServiceStoppingException">The service is stopping and starts no more runs.</exception>
    public async Task<RunHandle> StartRunAsync(RunStart start, RunWork work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(work);
        if (_stopping)
        {
            throw new ServiceStoppingException();
        }

        var record = new RunRecord
        {
            Id = Guid.NewGuid(),
            Kind = start.Kind,
            Status = RunStatusValue.Running,
            Trigger = start.Trigger,
            OwnerSid = start.OwnerSid,
            RepositoryId = start.Repository.Id,
            RepositoryName = start.Repository.Name,
            PlanId = start.Plan?.Id,
            PlanName = start.Plan?.Name,
            StartedAt = time.GetUtcNow(),
        };

        var handle = await RecordStartAsync(record, cancellationToken).ConfigureAwait(false);

        // Not awaited, as for a backup. ExecuteRunAsync never throws.
        _ = Task.Run(() => ExecuteRunAsync(handle, start, work), CancellationToken.None);
        return handle;
    }

    private async Task<RunHandle> RecordStartAsync(RunRecord record, CancellationToken cancellationToken)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
            db.Runs.Add(record);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        var handle = new RunHandle(record, metrics);
        _active[record.Id] = handle;
        metrics.Started(record.Kind);
        var kind = RunMetrics.NameOf(record.Kind);
        LogRunStarted(logger, record.Id, kind, record.RepositoryName, record.OwnerSid, record.Trigger);
        events.RunStarted(record);
        var feed = new FeedProgress();
        _feedProgress[record.Id] = feed;
        _ = Task.Run(() => FeedProgressAsync(handle, feed), CancellationToken.None);
        return handle;
    }

    /// <summary>Hands the run's latest progress to the event feed, at most every <see cref="FeedProgressInterval"/>, until it ends.</summary>
    private async Task FeedProgressAsync(RunHandle handle, FeedProgress feed)
    {
        using var subscription = handle.Watch();
        while (await subscription.Progress.WaitToReadAsync().ConfigureAwait(false))
        {
            if (subscription.Progress.TryRead(out var progress))
            {
                lock (feed.Lock)
                {
                    if (feed.Ended)
                    {
                        return;
                    }

                    events.RunProgress(handle.Started, progress);
                }

                await Task.Delay(FeedProgressInterval).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Records a run of <paramref name="start"/> that a condition held back, as Skipped with <paramref name="reason"/>. It
    /// never starts: the scheduler starts a new run once the condition clears.
    /// </summary>
    public Task<RunRecord> RecordSkippedAsync(BackupStart start, CodedMessage reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        return RecordSkippedAsync(
            new RunRecord
            {
                Kind = RunKindValue.Backup,
                Trigger = start.Trigger,
                OwnerSid = start.Request.OwnerSid ?? throw new ArgumentException("A service run always has an owner.", nameof(start)),
                RepositoryId = start.Repository.Id,
                RepositoryName = start.Repository.Name,
                Sources = [.. start.Request.Sources],
                PlanId = start.Request.Plan?.Id,
                PlanName = start.Request.Plan?.Name,
            },
            reason,
            cancellationToken);
    }

    /// <summary>Records a run of another kind (a maintenance run) that a condition held back, as Skipped with <paramref name="reason"/>.</summary>
    public Task<RunRecord> RecordSkippedAsync(RunStart start, CodedMessage reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        return RecordSkippedAsync(
            new RunRecord
            {
                Kind = start.Kind,
                Trigger = start.Trigger,
                OwnerSid = start.OwnerSid,
                RepositoryId = start.Repository.Id,
                RepositoryName = start.Repository.Name,
                PlanId = start.Plan?.Id,
                PlanName = start.Plan?.Name,
            },
            reason,
            cancellationToken);
    }

    private async Task<RunRecord> RecordSkippedAsync(RunRecord record, CodedMessage reason, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        record.Id = Guid.NewGuid();
        record.Status = RunStatusValue.Skipped;
        record.StartedAt = now;
        record.EndedAt = now;
        record.SetError(reason.Text, reason.Code, [.. reason.Args]);

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
        db.Runs.Add(record);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        metrics.Skipped(record.Kind);
        var kind = RunMetrics.NameOf(record.Kind);
        LogRunSkipped(logger, record.Id, kind, record.RepositoryName, reason.Text);
        await events.RunEndedAsync(record).ConfigureAwait(false);
        return record;
    }

    /// <summary>
    /// Marks every run the database still has as running Interrupted: the service stopped without ending it (a crash or
    /// a power loss). Called once at startup, before any client can start a run.
    /// </summary>
    public void RecoverInterruptedRuns()
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
        var now = time.GetUtcNow();
        foreach (var run in db.Runs.Where(r => r.Status == RunStatusValue.Running).ToList())
        {
            run.Status = RunStatusValue.Interrupted;
            run.EndedAt = now;
            run.SetError(
                "The service stopped while the run was in progress, and the run could not end cleanly. The next backup reuses the data it already stored.",
                Contracts.ServiceMessageCodes.InterruptedUncleanly);
            LogRunRecovered(logger, run.Id, run.StartedAt);
        }

        db.SaveChanges();
    }

    /// <summary>Deletes the shadow copy sets this service's requester recorded that no run holds (left by a crash).</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (shadowCopies is null)
        {
            return;
        }

        try
        {
            var deleted = await shadowCopies.DeleteOrphanedSetsAsync(cancellationToken).ConfigureAwait(false);
            if (deleted > 0)
            {
                LogOrphansDeleted(logger, deleted);
            }
        }
        catch (Exception ex) when (ex is VssException or IOException or UnauthorizedAccessException)
        {
            LogOrphanCleanupFailed(logger, ex);
        }
    }

    /// <summary>Interrupts every run in progress and waits for each to be recorded as Interrupted.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        var running = _active.Values.ToList();
        foreach (var run in running)
        {
            run.Interrupt();
        }

        try
        {
            await Task.WhenAll(running.Select(run => run.Ended)).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The host's shutdown timeout ran out; startup recovery records whatever did not end.
        }
    }

    private async Task ExecuteBackupAsync(RunHandle handle, BackupStart start)
    {
        var record = handle.Started;
        var warnings = new List<RunWarning>(start.Warnings);
        var queued = true;
        if (start.Priority == RunPriority.Background)
        {
            // Everything this run does from here on, on whichever thread, runs in background mode.
            BackgroundMode.EnterForCurrentFlow();
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var registered = scope.ServiceProvider.GetRequiredService<RegisteredRepositories>();
            using var opened = await registered.OpenAsync(start.Repository, handle.Token).ConfigureAwait(false);
            var repository = opened.Repository;
            repository.FileSystem = fileSystem;
            repository.Logger = logger;
            repository.LockWaitTimeout = start.LockWait;

            // Before anything is read: a standard user's backup reads only what that user may read (ADR 0008).
            using var account = start.Access.Acquire();
            var request = account is null ? start.Request : start.Request with { ReadGate = ReadAccess.Gate(fileSystem, account) };
            if (account is not null)
            {
                LogReadGated(logger, record.Id, account.Name);
            }

            metrics.Dequeued();
            queued = false;
            var result = shadowCopies is null
                ? await repository.BackupAsync(request, handle, handle.Token).ConfigureAwait(false)
                : await BackupThroughShadowCopyAsync(repository, shadowCopies, request, record.Id, handle).ConfigureAwait(false);

            record.Status = result.Outcome switch
            {
                RunOutcome.Succeeded => RunStatusValue.Succeeded,
                RunOutcome.CompletedWithWarnings => RunStatusValue.CompletedWithWarnings,
                RunOutcome.Cancelled => RunStatusValue.Cancelled,
                _ => RunStatusValue.Failed,
            };
            record.SnapshotId = result.SnapshotId;
            record.Error = result.Error;
            record.Files = result.Summary.Files;
            record.Dirs = result.Summary.Dirs;
            record.BytesRead = result.Summary.BytesRead;
            record.BytesAdded = result.Summary.BytesAdded;
            record.DurationMs = (long)result.Summary.Duration.TotalMilliseconds;
            warnings.AddRange(result.Warnings);
            if (record.Status == RunStatusValue.Succeeded && warnings.Count > 0)
            {
                record.Status = RunStatusValue.CompletedWithWarnings;
            }

            if (result.SnapshotId is not null)
            {
                metrics.BackupStored(result.Summary.Files, result.Summary.BytesAdded);
            }
        }
        catch (OperationCanceledException) when (handle.Token.IsCancellationRequested)
        {
            record.Status = RunStatusValue.Cancelled;
        }
        catch (Exception ex) when (ExpectedFailure(ex, start.Repository) is { } message)
        {
            RecordExpectedFailure(record, ex, message, start.Repository);
        }
#pragma warning disable CA1031 // A run's failure is recorded in its history, whatever it is; the service keeps going.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogRunCrashed(logger, record.Id, ex);
            record.Status = RunStatusValue.Failed;
            record.SetError($"Unexpected error: {ex.Message}", Contracts.ServiceMessageCodes.UnexpectedError, ex.Message);
        }

        if (record.Status == RunStatusValue.Cancelled && handle.Interrupted)
        {
            record.Status = RunStatusValue.Interrupted;
            record.SetError("The service stopped while the run was in progress. The next backup reuses the data it already stored.", Contracts.ServiceMessageCodes.BackupInterrupted);
        }

        await EndAsync(handle, queued, warnings).ConfigureAwait(false);
    }

    private async Task ExecuteRestoreAsync(RunHandle handle, RestoreStart start)
    {
        var record = handle.Started;
        var warnings = new List<RunWarning>();
        var queued = true;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var registered = scope.ServiceProvider.GetRequiredService<RegisteredRepositories>();

            // Opened as the service (the key, the share); the repository stays reached as the service throughout.
            using var opened = await registered.OpenAsync(start.Repository, handle.Token).ConfigureAwait(false);
            var repository = opened.Repository;
            repository.FileSystem = fileSystem;
            repository.Logger = logger;
            repository.LockWaitTimeout = start.LockWait;

            metrics.Dequeued();
            queued = false;

            // Everything the restore writes, it writes as the caller: only where they could write themselves (ADR 0008).
            var result = await WindowsIdentity.RunImpersonatedAsync(
                start.Caller.AccessToken,
                () => repository.RestoreAsync(start.Request, handle, handle.Token)).ConfigureAwait(false);

            record.Status = result.Outcome switch
            {
                RunOutcome.Succeeded => RunStatusValue.Succeeded,
                RunOutcome.CompletedWithWarnings => RunStatusValue.CompletedWithWarnings,
                RunOutcome.Cancelled => RunStatusValue.Cancelled,
                _ => RunStatusValue.Failed,
            };
            record.SnapshotId = result.SnapshotId;
            if (result.Outcome == RunOutcome.Failed)
            {
                record.SetError(
                    $"{result.Summary.FilesFailed} file(s) or folder(s) could not be restored because their data in the repository is damaged.",
                    Contracts.ServiceMessageCodes.RestoreDamagedFiles,
                    result.Summary.FilesFailed.ToString(CultureInfo.InvariantCulture));
            }

            record.Files = result.Summary.Files;
            record.Dirs = result.Summary.Dirs;
            record.BytesWritten = result.Summary.BytesWritten;
            record.FilesSkipped = result.Summary.FilesSkipped;
            record.FilesFailed = result.Summary.FilesFailed;
            record.FilesKeptBoth = result.Summary.FilesKeptBoth;
            record.DurationMs = (long)result.Summary.Duration.TotalMilliseconds;
            warnings.AddRange(result.Warnings);
        }
        catch (OperationCanceledException) when (handle.Token.IsCancellationRequested)
        {
            record.Status = RunStatusValue.Cancelled;
        }
        catch (Exception ex) when (ExpectedFailure(ex, start.Repository) is { } message)
        {
            RecordExpectedFailure(record, ex, message, start.Repository);
        }
#pragma warning disable CA1031 // A run's failure is recorded in its history, whatever it is; the service keeps going.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogRunCrashed(logger, record.Id, ex);
            record.Status = RunStatusValue.Failed;
            record.SetError($"Unexpected error: {ex.Message}", Contracts.ServiceMessageCodes.UnexpectedError, ex.Message);
        }
        finally
        {
            start.Caller.Dispose();
        }

        if (record.Status == RunStatusValue.Cancelled && handle.Interrupted)
        {
            record.Status = RunStatusValue.Interrupted;
            record.SetError("The service stopped while the restore was in progress. Files restored so far stay; restore again to complete it.", Contracts.ServiceMessageCodes.RestoreInterrupted);
        }

        await EndAsync(handle, queued, warnings).ConfigureAwait(false);
    }

    private async Task ExecuteRunAsync(RunHandle handle, RunStart start, RunWork work)
    {
        var record = handle.Started;
        var warnings = new List<RunWarning>();
        Contracts.RunEvent? report = null;
        var queued = true;
        if (start.Priority == RunPriority.Background)
        {
            BackgroundMode.EnterForCurrentFlow();
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var registered = scope.ServiceProvider.GetRequiredService<RegisteredRepositories>();
            using var opened = await registered.OpenAsync(start.Repository, handle.Token).ConfigureAwait(false);
            var repository = opened.Repository;
            repository.FileSystem = fileSystem;
            repository.Logger = logger;
            repository.LockWaitTimeout = start.LockWait;

            metrics.Dequeued();
            queued = false;
            var end = await work(repository, handle, handle.Token).ConfigureAwait(false);

            record.Status = end.Outcome switch
            {
                RunOutcome.Succeeded => RunStatusValue.Succeeded,
                RunOutcome.CompletedWithWarnings => RunStatusValue.CompletedWithWarnings,
                RunOutcome.Cancelled => RunStatusValue.Cancelled,
                _ => RunStatusValue.Failed,
            };
            if (end is { Error: { } error, ErrorCode: { } code })
            {
                record.SetError(error, code, [.. end.ErrorArgs]);
            }
            else
            {
                record.Error = end.Error;
            }

            end.Summarize?.Invoke(record);
            warnings.AddRange(end.Warnings);
            report = end.Report;
        }
        catch (OperationCanceledException) when (handle.Token.IsCancellationRequested)
        {
            record.Status = RunStatusValue.Cancelled;
        }
        catch (Exception ex) when (ExpectedFailure(ex, start.Repository) is { } message)
        {
            RecordExpectedFailure(record, ex, message, start.Repository);
        }
#pragma warning disable CA1031 // A run's failure is recorded in its history, whatever it is; the service keeps going.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogRunCrashed(logger, record.Id, ex);
            record.Status = RunStatusValue.Failed;
            record.SetError($"Unexpected error: {ex.Message}", Contracts.ServiceMessageCodes.UnexpectedError, ex.Message);
        }

        if (record.Status == RunStatusValue.Cancelled && handle.Interrupted)
        {
            record.Status = RunStatusValue.Interrupted;
            record.SetError("The service stopped while the run was in progress.", Contracts.ServiceMessageCodes.RunInterrupted);
        }

        await EndAsync(handle, queued, warnings, report).ConfigureAwait(false);
    }

    /// <summary>
    /// Records how a run ended with its warnings, takes it off the active runs and tells its watchers (with
    /// <paramref name="report"/>, what a verify, forget or prune found or did).
    /// </summary>
    private async Task EndAsync(RunHandle handle, bool queued, List<RunWarning> warnings, Contracts.RunEvent? report = null)
    {
        var record = handle.Started;
        record.EndedAt = time.GetUtcNow();
        record.WarningCount = warnings.Count;
        var warningRecords = warnings
            .Select((warning, index) => new RunWarningRecord
            {
                RunId = record.Id,
                Sequence = index,
                Path = warning.Path,
                Message = warning.Message,
                Code = warning.Code.Length > 0 ? warning.Code : null,
                Args = warning.Code.Length > 0 ? [.. warning.Args] : null,
            })
            .ToList();
        await RecordEndAsync(record, warningRecords).ConfigureAwait(false);

        _active.TryRemove(record.Id, out _);
        metrics.Ended(record.Kind, record.Status, queued);
        LogRunEnded(logger, record.Id, record.Status, record.SnapshotId, record.WarningCount);
        if (record.Status == RunStatusValue.Failed)
        {
            LogRunFailed(logger, record.Id, record.RepositoryName, record.Error);
        }

        // A new snapshot to index, or snapshots and trees to drop from the index cache.
        if (record.Kind is RunKindValue.Backup && record.SnapshotId is not null || record.Kind is RunKindValue.Forget or RunKindValue.Prune)
        {
            indexer.Request(record.RepositoryId);
        }

        // No progress after the end on the feed.
        if (_feedProgress.TryRemove(record.Id, out var feed))
        {
            lock (feed.Lock)
            {
                feed.Ended = true;
            }
        }

        await events.RunEndedAsync(record).ConfigureAwait(false);
        handle.Finish(new FinishedRun(record, warningRecords) { Report = report });
    }

    /// <summary>Whether a run's progress may still go to the event feed (not once it ended there).</summary>
    private sealed class FeedProgress
    {
        public Lock Lock { get; } = new();

        public bool Ended { get; set; }
    }

    /// <summary>Saves how the run ended. A failure to save is logged; startup recovery then marks the run Interrupted.</summary>
    private async Task RecordEndAsync(RunRecord record, List<RunWarningRecord> warnings)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
            db.Runs.Update(record);
            db.RunWarnings.AddRange(warnings);
            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (DbUpdateException ex)
        {
            LogRecordFailed(logger, record.Id, ex);
        }
    }

    /// <summary>
    /// The backup read through one shadow copy set taken for the run. Each source read live instead (VSS unavailable or
    /// failed, or not on a local volume) is logged as an error, so the fallback reaches the Event Log (story 42).
    /// </summary>
    private async Task<BackupResult> BackupThroughShadowCopyAsync(
        Repository repository, VssRequester requester, BackupRequest request, Guid runId, RunHandle handle)
    {
        var sources = await ShadowCopySources.TakeAsync(requester, request.Sources, handle.Token).ConfigureAwait(false);
        await using (sources.ConfigureAwait(false))
        {
            foreach (var warning in sources.Warnings)
            {
                LogShadowCopyFallback(logger, runId, warning.Path, warning.Message);
            }

            return await repository.BackupAsync(sources.ApplyTo(request), handle, handle.Token).ConfigureAwait(false);
        }
    }

    /// <summary>The message a run records for a failure that is not a bug: the repository or its key is not usable.</summary>
    /// <summary>Records a run that failed the expected way: its message, with its code when it has one.</summary>
    private static void RecordExpectedFailure(RunRecord record, Exception exception, string message, RepositoryRegistration repository)
    {
        record.Status = RunStatusValue.Failed;
        switch (exception)
        {
            case CryptographicException:
                record.SetError(message, Contracts.ServiceMessageCodes.StoredKeyUnusable, repository.Name);
                break;
            case RepositoryException { Code: { } code } coded:
                record.SetError(message, code, [.. coded.Args]);
                break;
            default:
                record.Error = message;
                break;
        }
    }

    internal static string? ExpectedFailure(Exception exception, RepositoryRegistration repository) => exception switch
    {
        RepositoryException or StorageException or StoredKeyMissingException or IOException or UnauthorizedAccessException => exception.Message,
        CryptographicException =>
            $"The stored key of repository '{repository.Name}' cannot be unprotected on this machine. Add the repository again with its password.",
        _ => null,
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} ({Kind}) into {Repository} started for {OwnerSid} ({Trigger})")]
    private static partial void LogRunStarted(ILogger logger, Guid runId, string kind, string repository, string ownerSid, string trigger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} ({Kind}) into {Repository} skipped: {Reason}")]
    private static partial void LogRunSkipped(ILogger logger, Guid runId, string kind, string repository, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} reads only what {Account} may read")]
    private static partial void LogReadGated(ILogger logger, Guid runId, string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} ended {Status} with snapshot {SnapshotId} and {Warnings} warnings")]
    private static partial void LogRunEnded(ILogger logger, Guid runId, RunStatusValue status, string? snapshotId, int warnings);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {RunId} into repository {Repository} failed: {Error}")]
    private static partial void LogRunFailed(ILogger logger, Guid runId, string repository, string? error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {RunId} reads {Source} live, without a shadow copy: {Reason}")]
    private static partial void LogShadowCopyFallback(ILogger logger, Guid runId, string? source, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {RunId} failed with an unexpected error")]
    private static partial void LogRunCrashed(ILogger logger, Guid runId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "How run {RunId} ended could not be recorded")]
    private static partial void LogRecordFailed(ILogger logger, Guid runId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId}, started {StartedAt}, was still running when the service stopped; recorded as Interrupted")]
    private static partial void LogRunRecovered(ILogger logger, Guid runId, DateTimeOffset startedAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} orphaned shadow copy sets left by an earlier service run")]
    private static partial void LogOrphansDeleted(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Orphaned shadow copy sets could not be deleted")]
    private static partial void LogOrphanCleanupFailed(ILogger logger, Exception exception);
}

/// <summary>What to back up, into which registered repository, and how long to wait for a conflicting lock.</summary>
/// <param name="Repository">The registered repository.</param>
/// <param name="Request">The backup, with <see cref="BackupRequest.OwnerSid"/> set to the account the run belongs to.</param>
/// <param name="Access">What the run may read for that account: whether it is gated, and with which token.</param>
/// <param name="LockWait">How long to wait for a conflicting repository lock.</param>
/// <param name="Trigger">What started it.</param>
/// <param name="Priority">The CPU and IO priority it runs at: normal for a client's request, background for a scheduled run.</param>
internal sealed record BackupStart(
    RepositoryRegistration Repository,
    BackupRequest Request,
    OwnerAccess Access,
    TimeSpan LockWait,
    string Trigger = RunTrigger.Manual,
    RunPriority Priority = RunPriority.Normal)
{
    /// <summary>More about what started it, for history; <see langword="null"/> for nothing more.</summary>
    public CodedMessage? TriggerDetails { get; init; }

    /// <summary>Warnings known before it starts, recorded first among its warnings; any makes a backup that succeeded Completed with warnings.</summary>
    public IReadOnlyList<RunWarning> Warnings { get; init; } = [];
}

/// <summary>The CPU and IO priority a run executes at (ADR 0015).</summary>
internal enum RunPriority
{
    /// <summary>A run a client asked for: as fast as the PC allows.</summary>
    Normal,

    /// <summary>A scheduled run: Windows background mode, so it does not slow down the user's work.</summary>
    Background,
}

/// <summary>What to restore from which registered repository, for whom, and how long to wait for a conflicting lock.</summary>
/// <param name="Repository">The registered repository.</param>
/// <param name="Request">The restore, naming the snapshot by its full ID (resolved among those the caller may see).</param>
/// <param name="OwnerSid">The account the run belongs to: the caller.</param>
/// <param name="Caller">
/// The caller's own copy of their impersonation token: the restore writes on it for the whole run, which disposes it.
/// </param>
/// <param name="LockWait">How long to wait for a conflicting repository lock.</param>
/// <param name="Trigger">What started it.</param>
internal sealed record RestoreStart(
    RepositoryRegistration Repository,
    RestoreRequest Request,
    string OwnerSid,
    WindowsIdentity Caller,
    TimeSpan LockWait,
    string Trigger = RunTrigger.Manual);

/// <summary>What a run is, whose it is, which registered repository it works on and how long it waits for a lock.</summary>
/// <param name="Kind">What it does.</param>
/// <param name="Repository">The registered repository.</param>
/// <param name="OwnerSid">The account the run belongs to.</param>
/// <param name="LockWait">How long to wait for a conflicting repository lock.</param>
/// <param name="Trigger">What started it.</param>
internal sealed record RunStart(RunKindValue Kind, RepositoryRegistration Repository, string OwnerSid, TimeSpan LockWait, string Trigger = RunTrigger.Manual)
{
    /// <summary>The plan it runs for (the forget after a plan's backup); <see langword="null"/> for none.</summary>
    public SnapshotPlan? Plan { get; init; }

    /// <summary>The CPU and IO priority it runs at: normal for a client's request, background for a scheduled run.</summary>
    public RunPriority Priority { get; init; } = RunPriority.Normal;
}

/// <summary>A run's work on its opened repository; cancelled through <paramref name="cancellationToken"/>.</summary>
/// <param name="repository">The run's repository, opened with the stored key.</param>
/// <param name="run">The run, which takes progress.</param>
/// <param name="cancellationToken">Cancelled when the run is cancelled or interrupted.</param>
internal delegate Task<RunEnd> RunWork(Repository repository, RunHandle run, CancellationToken cancellationToken);

/// <summary>How a run's work ended: what history records, and the report clients watching it get.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Warnings">Every warning, in order.</param>
internal sealed record RunEnd(RunOutcome Outcome, IReadOnlyList<RunWarning> Warnings)
{
    /// <summary>Why it failed; recorded in history.</summary>
    public string? Error { get; init; }

    /// <summary>The stable code of <see cref="Error"/> (Contracts.ServiceMessageCodes); <see langword="null"/> for none.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>The values <see cref="Error"/> names, for <see cref="ErrorCode"/>'s texts.</summary>
    public IReadOnlyList<string> ErrorArgs { get; init; } = [];

    /// <summary>What a verify, forget or prune found or did, for the clients watching; not recorded.</summary>
    public Contracts.RunEvent? Report { get; init; }

    /// <summary>Writes the summary run history keeps (problems found, space reclaimed, snapshots removed) into the run's record.</summary>
    public Action<RunRecord>? Summarize { get; init; }
}

/// <summary>The service is stopping and starts no more runs.</summary>
internal sealed class ServiceStoppingException : Exception
{
    public ServiceStoppingException()
        : base("The Shadow Backup service is stopping and starts no more runs. Try again once it has restarted.")
    {
    }

    public ServiceStoppingException(string message)
        : base(message)
    {
    }

    public ServiceStoppingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
