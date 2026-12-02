using System.Collections.Concurrent;
using System.Security.Cryptography;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.FileSystem;
using ShadowBackup.Service.State;
using ShadowBackup.Storage;
using ShadowBackup.Windows;

using Vss.Net;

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
    ILogger<RunCoordinator> logger,
    VssRequester? shadowCopies = null) : IHostedService
{
    /// <summary>What <see cref="RunRecord.Trigger"/> says for a run a client asked for.</summary>
    public const string ManualTrigger = "manual";

    private const string BackupKind = "backup";

    private readonly ConcurrentDictionary<Guid, RunHandle> _active = new();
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
            OwnerSid = start.Request.OwnerSid ?? throw new ArgumentException("A service run always has an owner.", nameof(start)),
            RepositoryId = start.Repository.Id,
            RepositoryName = start.Repository.Name,
            Sources = [.. start.Request.Sources],
            PlanId = start.Request.Plan?.Id,
            PlanName = start.Request.Plan?.Name,
            StartedAt = time.GetUtcNow(),
        };

        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
            db.Runs.Add(record);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        var handle = new RunHandle(record, metrics);
        _active[record.Id] = handle;
        metrics.Started(BackupKind);
        LogRunStarted(logger, record.Id, BackupKind, record.RepositoryName, record.OwnerSid, record.Trigger);

        // Not awaited: the run outlives the call that started it. ExecuteBackupAsync never throws.
        _ = Task.Run(() => ExecuteBackupAsync(handle, start), CancellationToken.None);
        return handle;
    }

    /// <summary>
    /// Records a run of <paramref name="start"/> that a condition held back, as Skipped with <paramref name="reason"/>. It
    /// never starts: the scheduler starts a new run once the condition clears.
    /// </summary>
    public async Task<RunRecord> RecordSkippedAsync(BackupStart start, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        var now = time.GetUtcNow();
        var record = new RunRecord
        {
            Id = Guid.NewGuid(),
            Kind = RunKindValue.Backup,
            Status = RunStatusValue.Skipped,
            Trigger = start.Trigger,
            OwnerSid = start.Request.OwnerSid ?? throw new ArgumentException("A service run always has an owner.", nameof(start)),
            RepositoryId = start.Repository.Id,
            RepositoryName = start.Repository.Name,
            Sources = [.. start.Request.Sources],
            PlanId = start.Request.Plan?.Id,
            PlanName = start.Request.Plan?.Name,
            StartedAt = now,
            EndedAt = now,
            Error = reason,
        };

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
        db.Runs.Add(record);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        metrics.Skipped(BackupKind);
        LogRunSkipped(logger, record.Id, record.PlanName, reason);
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
            run.Error = "The service stopped while the run was in progress, and the run could not end cleanly. The next backup reuses the data it already stored.";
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
        var warnings = new List<RunWarning>();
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

            metrics.Dequeued();
            queued = false;
            var result = shadowCopies is null
                ? await repository.BackupAsync(start.Request, handle, handle.Token).ConfigureAwait(false)
                : await ShadowCopySources.BackupAsync(repository, shadowCopies, start.Request, handle, handle.Token).ConfigureAwait(false);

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
            record.Status = RunStatusValue.Failed;
            record.Error = message;
        }
#pragma warning disable CA1031 // A run's failure is recorded in its history, whatever it is; the service keeps going.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogRunCrashed(logger, record.Id, ex);
            record.Status = RunStatusValue.Failed;
            record.Error = $"Unexpected error: {ex.Message}";
        }

        if (record.Status == RunStatusValue.Cancelled && handle.Interrupted)
        {
            record.Status = RunStatusValue.Interrupted;
            record.Error = "The service stopped while the run was in progress. The next backup reuses the data it already stored.";
        }

        record.EndedAt = time.GetUtcNow();
        record.WarningCount = warnings.Count;
        var warningRecords = warnings
            .Select((warning, index) => new RunWarningRecord { RunId = record.Id, Sequence = index, Path = warning.Path, Message = warning.Message })
            .ToList();
        await RecordEndAsync(record, warningRecords).ConfigureAwait(false);

        _active.TryRemove(record.Id, out _);
        metrics.Ended(BackupKind, record.Status.ToString(), queued);
        LogRunEnded(logger, record.Id, record.Status, record.SnapshotId, record.WarningCount);
        if (record.Status == RunStatusValue.Failed)
        {
            LogRunFailed(logger, record.Id, record.RepositoryName, record.Error);
        }

        handle.Finish(new FinishedRun(record, warningRecords));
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

    /// <summary>The message a run records for a failure that is not a bug: the repository or its key is not usable.</summary>
    private static string? ExpectedFailure(Exception exception, RepositoryRegistration repository) => exception switch
    {
        RepositoryException or StorageException or StoredKeyMissingException or IOException or UnauthorizedAccessException => exception.Message,
        CryptographicException =>
            $"The stored key of repository '{repository.Name}' cannot be unprotected on this machine. Add the repository again with its password.",
        _ => null,
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} ({Kind}) into {Repository} started for {OwnerSid} ({Trigger})")]
    private static partial void LogRunStarted(ILogger logger, Guid runId, string kind, string repository, string ownerSid, string trigger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} of plan {PlanName} skipped: {Reason}")]
    private static partial void LogRunSkipped(ILogger logger, Guid runId, string? planName, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} ended {Status} with snapshot {SnapshotId} and {Warnings} warnings")]
    private static partial void LogRunEnded(ILogger logger, Guid runId, RunStatusValue status, string? snapshotId, int warnings);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {RunId} into repository {Repository} failed: {Error}")]
    private static partial void LogRunFailed(ILogger logger, Guid runId, string repository, string? error);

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
/// <param name="LockWait">How long to wait for a conflicting repository lock.</param>
/// <param name="Trigger">What started it.</param>
/// <param name="Priority">The CPU and IO priority it runs at: normal for a client's request, background for a scheduled run.</param>
internal sealed record BackupStart(
    RepositoryRegistration Repository,
    BackupRequest Request,
    TimeSpan LockWait,
    string Trigger = RunCoordinator.ManualTrigger,
    RunPriority Priority = RunPriority.Normal);

/// <summary>The CPU and IO priority a run executes at (ADR 0015).</summary>
internal enum RunPriority
{
    /// <summary>A run a client asked for: as fast as the PC allows.</summary>
    Normal,

    /// <summary>A scheduled run: Windows background mode, so it does not slow down the user's work.</summary>
    Background,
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
