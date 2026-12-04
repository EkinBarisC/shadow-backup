using System.Collections.Concurrent;
using System.Threading.Channels;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using ShadowBackup.Service.Feed;
using ShadowBackup.Service.Runs;
using ShadowBackup.Service.State;
using ShadowBackup.Service.Usage;
using ShadowBackup.Windows;

namespace ShadowBackup.Service.Index;

/// <summary>
/// Keeps the Index cache in step with the registered repositories (ADR 0012), in the background at background priority.
/// A reconcile of a repository indexes the snapshots the cache lacks (only the trees not cached yet, newest snapshot
/// first), drops the snapshots the repository no longer has (forget, prune, another machine) and deletes the trees no
/// cached snapshot reaches. It runs for every repository when the service starts, and for one repository when it is
/// added, attached or removed, when a backup, forget or prune of it ends, and when a browse finds a snapshot not indexed.
/// A repository whose key was forgotten keeps its cached rows until it is removed.
/// When a reader of the cache fails it is checked, and rebuilt (every repository indexed again) if damaged.
/// From a request until its reconcile ends the repository's index is building: the feed says so
/// (<c>snapshot_index_changed</c>), and so does its usage, whose logical size counts only what is indexed.
/// </summary>
internal sealed partial class SnapshotIndexer(
    IServiceScopeFactory scopes, IndexStore store, IndexingGate gate, RepositoryUsageMonitor usage, ServiceEvents events, ILogger<SnapshotIndexer> logger)
    : BackgroundService
{
    private readonly Channel<Guid> _requests = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<Guid, byte> _pending = new();
    private readonly Lock _building = new();

    // Sent through the requests to check the cache after a reader failed; at most one waits at a time.
    private static readonly Guid CheckCache = Guid.Empty;
    private int _checkPending;

    /// <summary>Asks for repository <paramref name="repositoryId"/> to be reconciled; requests made before it starts are merged.</summary>
    public void Request(Guid repositoryId)
    {
        lock (_building)
        {
            if (!_pending.TryAdd(repositoryId, 0))
            {
                return;
            }

            BuildingChanged(repositoryId, building: true);
        }

        _requests.Writer.TryWrite(repositoryId);
    }

    /// <summary>The reconcile of <paramref name="repositoryId"/> ended: its index is complete, unless it was asked for again meanwhile.</summary>
    private void Reconciled(Guid repositoryId)
    {
        lock (_building)
        {
            if (!_pending.ContainsKey(repositoryId))
            {
                BuildingChanged(repositoryId, building: false);
            }
        }
    }

    private void BuildingChanged(Guid repositoryId, bool building)
    {
        if (usage.SetIndexBuilding(repositoryId, building))
        {
            events.SnapshotIndexChanged(repositoryId, building);
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Run(
        async () =>
        {
            BackgroundMode.EnterForCurrentFlow();
            store.Failed += OnCacheFailed;
            try
            {
                await RequestAllAsync(stoppingToken).ConfigureAwait(false);
                await foreach (var id in _requests.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
                {
                    if (id == CheckCache)
                    {
                        await CheckCacheAsync(stoppingToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await ReconcileAndMeasureAsync(id, stoppingToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            finally
            {
                store.Failed -= OnCacheFailed;
            }
        },
        stoppingToken);

    private void OnCacheFailed(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _checkPending, 1) == 0)
        {
            _requests.Writer.TryWrite(CheckCache);
        }
    }

    private async Task RequestAllAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
        foreach (var id in await db.Repositories.Select(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            Request(id);
        }
    }

    /// <summary>A reader failed: a damaged cache is rebuilt, and every repository indexed into it again.</summary>
    private async Task CheckCacheAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _checkPending, 0);
        try
        {
            if (store.RebuildIfDamaged(logger))
            {
                await RequestAllAsync(cancellationToken).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // The cache is only a cache: a failure is logged, and the next failure checks again.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogCacheCheckFailed(logger, ex);
        }
    }

    private async Task ReconcileAndMeasureAsync(Guid id, CancellationToken stoppingToken)
    {
        _pending.TryRemove(id, out _);
        try
        {
            await ReconcileAsync(id, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The cache is only a cache: a failure is logged, and the next request tries again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogReconcileFailed(logger, id, ex);
            if (ex is SqliteException)
            {
                store.ReportFailure();
            }
        }

        // The logical size comes from the cache just brought up to date; the stored bytes changed with the run. The index
        // is complete only once that measurement is in, so usage never says so with a logical size from before.
        try
        {
            await usage.MeasureAsync(id, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Usage is informational: a failure is logged, and the next reconcile measures again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogUsageFailed(logger, id, ex);
        }
        finally
        {
            Reconciled(id);
        }
    }

    private async Task ReconcileAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var registered = scope.ServiceProvider.GetRequiredService<RegisteredRepositories>();
        var registration = await registered.FindAsync(repositoryId.ToString("D"), cancellationToken).ConfigureAwait(false);
        if (registration is null || registration.Id != repositoryId)
        {
            using var writer = store.BeginWrite();
            var dropped = writer.RemoveRepository(repositoryId);
            writer.DeleteUnreferencedTrees();
            writer.Commit();
            LogRepositoryDropped(logger, repositoryId, dropped);
            return;
        }

        if (registration.ProtectedMasterKey is null)
        {
            return;
        }

        OpenedRepository opened;
        try
        {
            opened = await registered.OpenAsync(registration, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (RunCoordinator.ExpectedFailure(ex, registration) is { } message)
        {
            LogUnreachable(logger, registration.Name, message);
            return;
        }

        using (opened)
        {
            var snapshots = await opened.Repository.ListSnapshotsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            HashSet<string> cached;
            using (var writer = store.BeginWrite())
            {
                cached = writer.SnapshotIds(repositoryId);
                var vanished = cached.Except(snapshots.Select(s => s.Id)).ToList();
                foreach (var id in vanished)
                {
                    writer.RemoveSnapshot(repositoryId, id);
                }

                if (vanished.Count > 0)
                {
                    writer.DeleteUnreferencedTrees();
                    LogSnapshotsDropped(logger, registration.Name, vanished.Count);
                }

                writer.Commit();
            }

            TreeReader? reader = null;
            try
            {
                // The newest first: it is the one most likely to be browsed.
                foreach (var snapshot in snapshots.Where(s => !cached.Contains(s.Id)).Reverse())
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    reader ??= await opened.Repository.OpenTreeReaderAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        using var writer = store.BeginWrite();
                        var root = await writer.IndexTreeAsync(snapshot.Tree, reader.ReadTreeAsync, cancellationToken).ConfigureAwait(false);
                        writer.AddSnapshot(repositoryId, snapshot, root);
                        writer.Commit();
                        LogIndexed(logger, snapshot.Id, registration.Name);
                    }
                    catch (RepositoryException ex)
                    {
                        // Left out of the cache: a browse reads it from the repository and reports the same error.
                        LogSnapshotUnreadable(logger, snapshot.Id, registration.Name, ex.Message);
                    }
                }
            }
            finally
            {
                reader?.Dispose();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Indexed snapshot {SnapshotId} of repository '{Repository}'")]
    private static partial void LogIndexed(ILogger logger, string snapshotId, string repository);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dropped {Count} snapshots of repository '{Repository}' from the index cache: the repository no longer has them")]
    private static partial void LogSnapshotsDropped(ILogger logger, string repository, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dropped {Count} snapshots of the removed repository {RepositoryId} from the index cache")]
    private static partial void LogRepositoryDropped(ILogger logger, Guid repositoryId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "The index cache of repository '{Repository}' was not brought up to date: {Reason}")]
    private static partial void LogUnreachable(ILogger logger, string repository, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Snapshot {SnapshotId} of repository '{Repository}' cannot be indexed: {Reason}")]
    private static partial void LogSnapshotUnreadable(ILogger logger, string snapshotId, string repository, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Measuring the usage of repository {RepositoryId} failed")]
    private static partial void LogUsageFailed(ILogger logger, Guid repositoryId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Checking the index cache after a reader failed did not succeed")]
    private static partial void LogCacheCheckFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Bringing the index cache of repository {RepositoryId} up to date failed")]
    private static partial void LogReconcileFailed(ILogger logger, Guid repositoryId, Exception exception);
}
