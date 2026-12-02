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
    public Task<RunHandle> StartBackupAsync(BackupStart start, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        var run = new RunStart(
            RunKindValue.Backup,
            start.Repository,
            start.Request.OwnerSid ?? throw new ArgumentException("A service run always has an owner.", nameof(start)),
            start.LockWait,
            start.Trigger)
        {
            Sources = start.Request.Sources,
            PlanId = start.Request.Plan?.Id,
            PlanName = start.Request.Plan?.Name,
        };
        return StartRunAsync(run, (repository, handle, token) => BackupAsync(repository, start.Request, handle, token), cancellationToken);
    }

    /// <summary>
    /// Records a new run of any kind and starts <paramref name="work"/> in the background on the opened repository. The
    /// run belongs to the service from here on: it ends on its own, by <see cref="RunHandle.Cancel"/>, or when the
    /// service stops. A failure to open the repository, and anything <paramref name="work"/> throws, is recorded as the
    /// run's failure.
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
            Sources = [.. start.Sources],
            PlanId = start.PlanId,
            PlanName = start.PlanName,
            StartedAt = time.GetUtcNow(),
        };

        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
            db.Runs.Add(record);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        var kind = KindName(start.Kind);
        var handle = new RunHandle(record, metrics);
        _active[record.Id] = handle;
        metrics.Started(kind);
        LogRunStarted(logger, record.Id, kind, record.RepositoryName, record.OwnerSid, record.Trigger);

        // Not awaited: the run outlives the call that started it. ExecuteAsync never throws.
        _ = Task.Run(() => ExecuteAsync(handle, start, work), CancellationToken.None);
        return handle;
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

    private async Task<RunEnd> BackupAsync(Repository repository, BackupRequest request, RunHandle handle, CancellationToken cancellationToken)
    {
        var result = shadowCopies is null
            ? await repository.BackupAsync(request, handle, cancellationToken).ConfigureAwait(false)
            : await ShadowCopySources.BackupAsync(repository, shadowCopies, request, handle, cancellationToken).ConfigureAwait(false);
        if (result.SnapshotId is not null)
        {
            metrics.BackupStored(result.Summary.Files, result.Summary.BytesAdded);
        }

        return new RunEnd(result.Outcome, result.Warnings) { Error = result.Error, SnapshotId = result.SnapshotId, Backup = result.Summary };
    }

    private async Task ExecuteAsync(RunHandle handle, RunStart start, RunWork work)
    {
        var record = handle.Started;
        var warnings = new List<RunWarning>();
        Contracts.RunEvent? report = null;
        var queued = true;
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
            record.SnapshotId = end.SnapshotId;
            record.Error = end.Error;
            if (end.Backup is { } summary)
            {
                record.Files = summary.Files;
                record.Dirs = summary.Dirs;
                record.BytesRead = summary.BytesRead;
                record.BytesAdded = summary.BytesAdded;
                record.DurationMs = (long)summary.Duration.TotalMilliseconds;
            }

            warnings.AddRange(end.Warnings);
            report = end.Report;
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
            record.Error = start.Kind == RunKindValue.Backup
                ? "The service stopped while the run was in progress. The next backup reuses the data it already stored."
                : "The service stopped while the run was in progress.";
        }

        record.EndedAt = time.GetUtcNow();
        record.WarningCount = warnings.Count;
        var warningRecords = warnings
            .Select((warning, index) => new RunWarningRecord { RunId = record.Id, Sequence = index, Path = warning.Path, Message = warning.Message })
            .ToList();
        await RecordEndAsync(record, warningRecords).ConfigureAwait(false);

        _active.TryRemove(record.Id, out _);
        metrics.Ended(KindName(start.Kind), record.Status.ToString(), queued);
        LogRunEnded(logger, record.Id, record.Status, record.SnapshotId, record.WarningCount);
        if (record.Status == RunStatusValue.Failed)
        {
            LogRunFailed(logger, record.Id, record.RepositoryName, record.Error);
        }

        handle.Finish(new FinishedRun(record, warningRecords) { Report = report });
    }

    /// <summary>The run kind's name in metrics and logs.</summary>
    private static string KindName(RunKindValue kind) => kind switch
    {
        RunKindValue.Backup => "backup",
        RunKindValue.Verify => "verify",
        RunKindValue.Forget => "forget",
        RunKindValue.Prune => "prune",
        RunKindValue.ChangePassword => "change-password",
        RunKindValue.NewRecoveryKey => "new-recovery-key",
        _ => "unknown",
    };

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
internal sealed record BackupStart(RepositoryRegistration Repository, BackupRequest Request, TimeSpan LockWait, string Trigger = RunCoordinator.ManualTrigger);

/// <summary>What a run is, whose it is, which registered repository it works on and how long it waits for a lock.</summary>
/// <param name="Kind">What it does.</param>
/// <param name="Repository">The registered repository.</param>
/// <param name="OwnerSid">The account the run belongs to.</param>
/// <param name="LockWait">How long to wait for a conflicting repository lock.</param>
/// <param name="Trigger">What started it.</param>
internal sealed record RunStart(RunKindValue Kind, RepositoryRegistration Repository, string OwnerSid, TimeSpan LockWait, string Trigger = RunCoordinator.ManualTrigger)
{
    /// <summary>A backup's sources, recorded in history.</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];

    /// <summary>The plan it runs for, recorded in history.</summary>
    public Guid? PlanId { get; init; }

    /// <summary>The plan's name, recorded in history.</summary>
    public string? PlanName { get; init; }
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

    /// <summary>A backup's new snapshot.</summary>
    public string? SnapshotId { get; init; }

    /// <summary>A backup's summary, recorded in history.</summary>
    public BackupSummary? Backup { get; init; }

    /// <summary>What a verify, forget or prune found or did, for the clients watching; not recorded.</summary>
    public Contracts.RunEvent? Report { get; init; }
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
