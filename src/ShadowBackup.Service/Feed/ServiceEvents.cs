using System.Data.Common;
using System.Threading.Channels;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Plans;
using ShadowBackup.Service.Rpc;
using ShadowBackup.Service.State;

using CoreBackupProgress = ShadowBackup.BackupProgress;
using CorePruneProgress = ShadowBackup.PruneProgress;
using CoreRestoreProgress = ShadowBackup.RestoreProgress;
using CoreVerifyProgress = ShadowBackup.VerifyProgress;

namespace ShadowBackup.Service.Feed;

/// <summary>
/// The service-wide event feed (<c>Events.Watch</c>): every change to runs, plans and repositories is published here
/// with the account it belongs to, and fanned out to each watching client that may see it (ADR 0008): a standard user
/// gets their own runs' and plans' events, everyone gets repository and update events, administrators get everything.
/// </summary>
/// <remarks>
/// Each watcher has a bounded backlog. A watcher that falls that far behind is dropped (its subscription faults with
/// <see cref="FeedOverflowException"/>) rather than slowing the service or growing without bound; the client reconnects
/// and starts again from a fresh snapshot.
/// </remarks>
internal sealed partial class ServiceEvents(IServiceScopeFactory scopes, ILogger<ServiceEvents> logger) : IDisposable
{
    /// <summary>How many events a watcher may have unread before it is dropped.</summary>
    internal const int Backlog = 4096;

    private readonly Lock _lock = new();
    private readonly List<Subscription> _subscriptions = [];

    // A plan's events are read from the database and published one at a time, so they reach the feed in the order of
    // the changes they tell: a change read before another (or before the plan was deleted) is published before it.
    private readonly SemaphoreSlim _planEvents = new(1, 1);

    /// <summary>
    /// Starts receiving events: those of <paramref name="ownerFilter"/>'s runs and plans (every account's for
    /// <see langword="null"/>) and every repository event. Subscribe before reading the state the events change.
    /// </summary>
    public Subscription Subscribe(string? ownerFilter)
    {
        var subscription = new Subscription(this, ownerFilter);
        lock (_lock)
        {
            _subscriptions.Add(subscription);
        }

        return subscription;
    }

    /// <summary>Hands <paramref name="serviceEvent"/> to every watcher that may see it; <paramref name="ownerSid"/> <see langword="null"/>: everyone may.</summary>
    public void Publish(ServiceEvent serviceEvent, string? ownerSid)
    {
        ArgumentNullException.ThrowIfNull(serviceEvent);
        lock (_lock)
        {
            foreach (var subscription in _subscriptions.ToList())
            {
                if (subscription.MaySee(ownerSid) && !subscription.Writer.TryWrite(serviceEvent))
                {
                    LogWatcherDropped(logger, Backlog);
                    subscription.Writer.TryComplete(new FeedOverflowException());
                    _subscriptions.Remove(subscription);
                }
            }
        }
    }

    /// <summary>
    /// Hands each watcher the event <paramref name="build"/> makes for its owner filter (<see langword="null"/> for an
    /// administrator): for a change everyone sees, but each in their own terms (a repository's usage).
    /// </summary>
    public void PublishEach(Func<string?, ServiceEvent> build)
    {
        ArgumentNullException.ThrowIfNull(build);
        lock (_lock)
        {
            foreach (var subscription in _subscriptions.ToList())
            {
                if (!subscription.Writer.TryWrite(build(subscription.OwnerFilter)))
                {
                    LogWatcherDropped(logger, Backlog);
                    subscription.Writer.TryComplete(new FeedOverflowException());
                    _subscriptions.Remove(subscription);
                }
            }
        }
    }

    public void RunStarted(RunRecord run)
    {
        ArgumentNullException.ThrowIfNull(run);
        Publish(new ServiceEvent { RunStarted = RunsRpc.ToInfo(run) }, run.OwnerSid);
    }

    public void RunProgress(RunRecord run, object progress) =>
        Publish(new ServiceEvent { RunProgress = ProgressOf(run.Id, progress) }, run.OwnerSid);

    /// <summary>
    /// A run ended (or was held back and recorded as Skipped): its warning count when it has warnings, how it ended, and,
    /// for a plan's backup, the plan with its new last run and last success.
    /// </summary>
    public async Task RunEndedAsync(RunRecord run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.WarningCount > 0)
        {
            Publish(new ServiceEvent { RunWarnings = new RunWarningsEvent { RunId = run.Id.ToString("D"), WarningCount = (uint)run.WarningCount } }, run.OwnerSid);
        }

        Publish(new ServiceEvent { RunEnded = RunsRpc.ToInfo(run) }, run.OwnerSid);
        if (run.Kind == RunKindValue.Backup && run.Status != RunStatusValue.Skipped && run.PlanId is { } plan)
        {
            await PlanChangedAsync(plan, PlanChange.Changed).ConfigureAwait(false);
        }
    }

    /// <summary>Publishes the plan as it is saved now, as <paramref name="change"/>; nothing when it no longer exists.</summary>
    public async Task PlanChangedAsync(Guid planId, PlanChange change)
    {
        lock (_lock)
        {
            if (_subscriptions.Count == 0)
            {
                // Nobody watches: no need to read the plan.
                return;
            }
        }

        await _planEvents.WaitAsync().ConfigureAwait(false);
        try
        {
            PlanInfo? info;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                info = await scope.ServiceProvider.GetRequiredService<PlanInfos>().InfoAsync(planId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException)
            {
                // The service is stopping (its database or scope already gone: ObjectDisposedException is an
                // InvalidOperationException). A change that cannot be read is not told; the run or edit it follows
                // stands, and clients get a fresh snapshot when they reconnect.
                LogPlanNotPublished(logger, planId, ex);
                return;
            }

            if (info is null)
            {
                return;
            }

            var serviceEvent = change switch
            {
                PlanChange.Created => new ServiceEvent { PlanCreated = info },
                PlanChange.Paused => new ServiceEvent { PlanPaused = info },
                PlanChange.Resumed => new ServiceEvent { PlanResumed = info },
                PlanChange.WaitingChanged => new ServiceEvent { PlanWaitingChanged = info },
                _ => new ServiceEvent { PlanChanged = info },
            };
            Publish(serviceEvent, info.OwnerSid);
        }
        finally
        {
            _planEvents.Release();
        }
    }

    /// <summary>
    /// Publishes that <paramref name="plan"/> was deleted (call it once the deletion is saved): after any change of it
    /// being read now, and before any read later, which finds the plan gone and tells nothing.
    /// </summary>
    public async Task PlanDeletedAsync(PlanInfo plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        await _planEvents.WaitAsync().ConfigureAwait(false);
        try
        {
            Publish(new ServiceEvent { PlanDeleted = new PlanDeletedEvent { PlanId = plan.Id, OwnerSid = plan.OwnerSid, Name = plan.Definition.Name } }, plan.OwnerSid);
        }
        finally
        {
            _planEvents.Release();
        }
    }

    public void RepositoryAdded(RepositoryRegistration repository) => Publish(new ServiceEvent { RepositoryAdded = RepositoriesRpc.ToInfo(repository) }, ownerSid: null);

    public void RepositoryChanged(RepositoryRegistration repository) => Publish(new ServiceEvent { RepositoryChanged = RepositoriesRpc.ToInfo(repository) }, ownerSid: null);

    public void RepositoryRemoved(RepositoryRegistration repository) => Publish(new ServiceEvent { RepositoryRemoved = RepositoriesRpc.ToInfo(repository) }, ownerSid: null);

    /// <summary>A repository's index cache started being brought up to date (<paramref name="building"/>) or is complete again.</summary>
    public void SnapshotIndexChanged(Guid repositoryId, bool building) =>
        Publish(new ServiceEvent { SnapshotIndexChanged = new SnapshotIndexChangedEvent { RepositoryId = repositoryId.ToString("D"), Building = building } }, ownerSid: null);

    /// <summary>The update check found a newer release than any it told about before; everyone may see it.</summary>
    public void UpdateAvailable(AvailableRelease release) => Publish(new ServiceEvent { UpdateAvailable = release }, ownerSid: null);

    /// <summary>The update check's status changed; everyone may see it.</summary>
    public void UpdateStatusChanged(UpdateStatus status) => Publish(new ServiceEvent { UpdateStatusChanged = status }, ownerSid: null);

    /// <summary>A run's progress (a Core <see cref="CoreBackupProgress"/> or <see cref="CoreRestoreProgress"/>) as the feed carries it.</summary>
    internal static RunProgressEvent ProgressOf(Guid runId, object progress)
    {
        var message = new RunProgressEvent { RunId = runId.ToString("D") };
        switch (progress)
        {
            case CoreBackupProgress backup:
                message.Backup = new Contracts.BackupProgress
                {
                    Files = backup.Files,
                    Dirs = backup.Dirs,
                    BytesRead = backup.BytesRead,
                    BytesReused = backup.BytesReused,
                    BytesAdded = backup.BytesAdded,
                    TotalFiles = backup.TotalFiles,
                    TotalBytes = backup.TotalBytes,
                    CountingFinished = backup.CountingFinished,
                    CurrentPath = backup.CurrentPath ?? string.Empty,
                };
                break;
            case CoreRestoreProgress restore:
                message.Restore = new Contracts.RestoreProgress
                {
                    FilesTotal = restore.FilesTotal,
                    BytesTotal = restore.BytesTotal,
                    FilesDone = restore.FilesDone,
                    BytesDone = restore.BytesDone,
                    CurrentPath = restore.CurrentPath ?? string.Empty,
                };
                break;
            case CorePruneProgress prune:
                message.Prune = RunsRpc.ToProgress(prune);
                break;
            case CoreVerifyProgress verify:
                message.Verify = RunsRpc.ToProgress(verify);
                break;
            default:
                throw new ArgumentException($"A run reported progress of an unknown kind: {progress.GetType().Name}.", nameof(progress));
        }

        return message;
    }

    public void Dispose() => _planEvents.Dispose();

    private void Unsubscribe(Subscription subscription)
    {
        lock (_lock)
        {
            _subscriptions.Remove(subscription);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A client watching the event feed fell {Backlog} events behind and was dropped; it reconnects for a fresh snapshot")]
    private static partial void LogWatcherDropped(ILogger logger, int backlog);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plan {PlanId} changed but could not be read to tell watching clients")]
    private static partial void LogPlanNotPublished(ILogger logger, Guid planId, Exception exception);

    /// <summary>One watcher of the feed. Dispose it to stop watching.</summary>
    internal sealed class Subscription : IDisposable
    {
        private readonly ServiceEvents _owner;
        private readonly string? _ownerFilter;
        private readonly Channel<ServiceEvent> _channel = Channel.CreateBounded<ServiceEvent>(
            new BoundedChannelOptions(Backlog) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        public Subscription(ServiceEvents owner, string? ownerFilter)
        {
            _owner = owner;
            _ownerFilter = ownerFilter;
        }

        /// <summary>The events, in the order they were published. Faults with <see cref="FeedOverflowException"/> when the watcher is dropped.</summary>
        public ChannelReader<ServiceEvent> Events => _channel.Reader;

        internal ChannelWriter<ServiceEvent> Writer => _channel.Writer;

        /// <summary>The account whose events it receives; <see langword="null"/> for every account's.</summary>
        internal string? OwnerFilter => _ownerFilter;

        internal bool MaySee(string? ownerSid) =>
            ownerSid is null || Authorization.Caller.Passes(_ownerFilter, ownerSid);

        public void Dispose()
        {
            _owner.Unsubscribe(this);
            _channel.Writer.TryComplete();
        }
    }
}

/// <summary>How a plan changed, which decides the event that carries it.</summary>
internal enum PlanChange
{
    Created,
    Changed,
    Paused,
    Resumed,
    WaitingChanged,
}

/// <summary>A watcher fell too far behind the feed and was dropped.</summary>
internal sealed class FeedOverflowException : Exception
{
    public FeedOverflowException()
        : base($"This client fell more than {ServiceEvents.Backlog} events behind the event feed. Watch again for a fresh snapshot.")
    {
    }

    public FeedOverflowException(string message)
        : base(message)
    {
    }

    public FeedOverflowException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
