using Google.Protobuf.WellKnownTypes;

using Grpc.Core;

using Microsoft.Data.Sqlite;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Index;

namespace ShadowBackup.Service.Rpc;

internal sealed partial class SnapshotsRpc
{
    /// <summary>
    /// <c>Snapshots.FileHistory</c>: the distinct versions of one file across the caller's visible snapshots. Which
    /// snapshots exist and who may see them comes from the repository; their trees from the cache where indexed.
    /// </summary>
    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task<FileHistoryReply> FileHistory(FileHistoryRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            throw ErrorDetailTrailer.Refusal(StatusCode.InvalidArgument, ServiceMessageCodes.FileHistoryNeedsPath, "Give the path of a file inside the snapshots.");
        }

        var caller = Caller.Of(context);
        var cancellationToken = context.CancellationToken;
        var registration = await SnapshotAccess.FindAsync(registered, request.Repository, cancellationToken).ConfigureAwait(false);
        using var opened = await SnapshotAccess.OpenAsync(registered, registration, cancellationToken).ConfigureAwait(false);

        try
        {
            var snapshots = await opened.Repository.ListSnapshotsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var visible = snapshots.Where(snapshot => SnapshotAccess.CanSee(caller, snapshot)).ToList();
            try
            {
                using var cache = index.Read();
                var indexed = visible.All(snapshot => cache.HasSnapshot(registration.Id, snapshot.Id));
                if (!indexed)
                {
                    indexer.Request(registration.Id);
                }

                return await HistoryAsync(cache, indexed, opened.Repository, visible, request.Path, cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException ex)
            {
                LogCacheFailed(logger, ex);
                index.ReportFailure();
                return await HistoryAsync(null, false, opened.Repository, visible, request.Path, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (RepositoryException ex)
        {
            throw SnapshotAccess.ToRpcException(ex);
        }
    }

    private static async Task<FileHistoryReply> HistoryAsync(
        IndexReader? cache, bool indexed, Repository repository, IReadOnlyList<SnapshotInfo> visible, string path, CancellationToken cancellationToken)
    {
        using var trees = new BrowseTrees(cache, repository.OpenTreeReaderAsync);
        var versions = await Index.FileHistory.OfAsync(trees, visible, path, cancellationToken).ConfigureAwait(false);
        var reply = new FileHistoryReply { IndexBuilding = !indexed };
        foreach (var version in versions)
        {
            var contract = new FileVersion
            {
                Fingerprint = version.Fingerprint,
                Size = version.Size,
                Mtime = version.Mtime is { } mtime ? Timestamp.FromDateTimeOffset(mtime) : null,
            };
            contract.Snapshots.AddRange(version.Holders.Select(holder => new FileVersionSnapshot
            {
                Id = holder.Snapshot.Id,
                Time = Timestamp.FromDateTimeOffset(holder.Snapshot.Time),
                Path = holder.Path,
            }));
            reply.Versions.Add(contract);
        }

        return reply;
    }
}
