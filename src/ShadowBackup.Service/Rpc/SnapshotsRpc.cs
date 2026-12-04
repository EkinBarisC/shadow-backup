using Google.Protobuf.WellKnownTypes;

using Grpc.Core;

using Microsoft.Data.Sqlite;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Index;
using ShadowBackup.Service.State;

using Duration = Google.Protobuf.WellKnownTypes.Duration;

namespace ShadowBackup.Service.Rpc;

/// <summary>
/// <c>Snapshots</c>: list and browse a registered repository's snapshots, filtered by owner (ADR 0008). Browse reads trees
/// from the index cache (ADR 0012) once a snapshot is indexed, and from the repository until then.
/// </summary>
internal sealed partial class SnapshotsRpc(
    RegisteredRepositories registered, IndexStore index, SnapshotIndexer indexer, ILogger<SnapshotsRpc> logger) : Contracts.Snapshots.SnapshotsBase
{
    // For the other parts of this class (primary constructor parameters are in scope only in this one).
    private RegisteredRepositories Registered => registered;

    private IndexStore IndexCache => index;

    private SnapshotIndexer Indexer => indexer;

    private ILogger<SnapshotsRpc> Logger => logger;

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task<ListSnapshotsReply> List(ListSnapshotsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var registration = await SnapshotAccess.FindAsync(registered, request.Repository, context.CancellationToken).ConfigureAwait(false);
        using var opened = await SnapshotAccess.OpenAsync(registered, registration, context.CancellationToken).ConfigureAwait(false);

        var filter = new SnapshotFilter
        {
            Paths = [.. request.Paths],
            Tags = [.. request.Tags],
            Plan = request.Plan.Length > 0 ? request.Plan : null,
        };
        IReadOnlyList<SnapshotInfo> snapshots;
        try
        {
            snapshots = await opened.Repository.ListSnapshotsAsync(filter, context.CancellationToken).ConfigureAwait(false);
        }
        catch (RepositoryException ex)
        {
            throw SnapshotAccess.ToRpcException(ex);
        }

        var reply = new ListSnapshotsReply();
        reply.Snapshots.AddRange(snapshots.Where(snapshot => SnapshotAccess.CanSee(caller, snapshot)).Select(ToContract));
        return reply;
    }

    [AuthorizeCaller(CallerRequirement.OwnerOfResource)]
    public override async Task<BrowseSnapshotReply> Browse(BrowseSnapshotRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var cancellationToken = context.CancellationToken;
        var registration = await SnapshotAccess.FindAsync(registered, request.Repository, cancellationToken).ConfigureAwait(false);
        using var opened = await SnapshotAccess.OpenAsync(registered, registration, cancellationToken).ConfigureAwait(false);

        try
        {
            // The repository decides which snapshots exist and who may see them; the cache only holds their trees.
            var snapshots = await opened.Repository.ListSnapshotsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var snapshot = SnapshotAccess.Resolve(snapshots, request.Snapshot, caller);
            var previous = PreviousOf(snapshot, snapshots.Where(s => SnapshotAccess.CanSee(caller, s)));
            try
            {
                using var cache = index.Read();
                var indexed = cache.HasSnapshot(registration.Id, snapshot.Id);
                if (!indexed)
                {
                    indexer.Request(registration.Id);
                }

                return await BrowseAsync(cache, indexed, opened.Repository, snapshot, previous, request, cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException ex)
            {
                // Never wrong, only slower: a cache that fails is bypassed, and rebuilt if it is damaged.
                LogCacheFailed(logger, ex);
                index.ReportFailure();
                return await BrowseAsync(null, false, opened.Repository, snapshot, previous, request, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (RepositoryException ex)
        {
            throw SnapshotAccess.ToRpcException(ex);
        }
        catch (FormatException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }
    }

    private static async Task<BrowseSnapshotReply> BrowseAsync(
        IndexReader? cache, bool indexed, Repository repository, SnapshotInfo snapshot, SnapshotInfo? previous, BrowseSnapshotRequest request, CancellationToken cancellationToken)
    {
        using var trees = new BrowseTrees(cache, repository.OpenTreeReaderAsync);
        var page = await SnapshotBrowser.BrowseAsync(
            trees,
            snapshot.Tree,
            previous?.Tree,
            request.Path.Length > 0 ? request.Path : null,
            request.Recursive,
            (int)Math.Min(request.PageSize, int.MaxValue),
            request.Cursor,
            cancellationToken).ConfigureAwait(false);

        var reply = new BrowseSnapshotReply { SnapshotId = snapshot.Id, NextCursor = page.NextCursor ?? string.Empty, IndexBuilding = !indexed };
        reply.Entries.AddRange(page.Entries.Select(ToContract));
        return reply;
    }

    /// <summary>
    /// The snapshot <paramref name="snapshot"/> is compared with for <c>changed</c>: the latest earlier one of the same
    /// plan, or for a manual backup of the same host and sources (the Parent rule, docs/format.md §13.1).
    /// </summary>
    private static SnapshotInfo? PreviousOf(SnapshotInfo snapshot, IEnumerable<SnapshotInfo> visible) => visible
        .Where(s => s.Id != snapshot.Id
            && (s.Time < snapshot.Time || (s.Time == snapshot.Time && string.CompareOrdinal(s.Id, snapshot.Id) < 0))
            && (snapshot.Plan is { } plan
                ? s.Plan?.Id == plan.Id
                : s.Plan is null
                    && string.Equals(s.Host, snapshot.Host, StringComparison.OrdinalIgnoreCase)
                    && s.Paths.SequenceEqual(snapshot.Paths, StringComparer.OrdinalIgnoreCase)))
        .OrderBy(s => s.Time)
        .ThenBy(s => s.Id, StringComparer.Ordinal)
        .LastOrDefault();

    private static Snapshot ToContract(SnapshotInfo snapshot)
    {
        var contract = new Snapshot
        {
            Id = snapshot.Id,
            Time = Timestamp.FromDateTimeOffset(snapshot.Time),
            Parent = snapshot.Parent ?? string.Empty,
            Host = snapshot.Host,
            Plan = snapshot.Plan is { } plan ? new PlanRef { Id = plan.Id.ToString("D"), Name = plan.Name } : null,
            Outcome = snapshot.Outcome == RunOutcome.CompletedWithWarnings ? SnapshotOutcome.CompletedWithWarnings : SnapshotOutcome.Succeeded,
            Summary = new Contracts.BackupSummary
            {
                Files = snapshot.Summary.Files,
                Dirs = snapshot.Summary.Dirs,
                BytesRead = snapshot.Summary.BytesRead,
                BytesAdded = snapshot.Summary.BytesAdded,
                Warnings = (uint)snapshot.Summary.Warnings,
                Duration = Duration.FromTimeSpan(snapshot.Summary.Duration),
            },
            OwnerSid = snapshot.OwnerSid ?? string.Empty,
            ShadowCopy = snapshot.ShadowCopy,
        };
        contract.Paths.AddRange(snapshot.Paths);
        contract.Tags.AddRange(snapshot.Tags);
        return contract;
    }

    private static SnapshotEntry ToContract(SnapshotBrowser.Entry listed)
    {
        var entry = listed.Item;
        var contract = new SnapshotEntry
        {
            Path = listed.Path,
            Changed = listed.Changed,
            Type = entry.Type switch
            {
                TreeEntryType.Dir => SnapshotEntryType.Dir,
                TreeEntryType.Symlink => SnapshotEntryType.Symlink,
                TreeEntryType.Junction => SnapshotEntryType.Junction,
                _ => SnapshotEntryType.File,
            },
            Mtime = entry.Mtime is { } mtime ? Timestamp.FromDateTimeOffset(mtime) : null,
            LinkTarget = entry.LinkTarget ?? string.Empty,
        };
        if (entry.Size is { } size)
        {
            contract.Size = size;
        }

        return contract;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The index cache failed; browsing from the repository instead")]
    private static partial void LogCacheFailed(ILogger logger, Exception exception);
}
