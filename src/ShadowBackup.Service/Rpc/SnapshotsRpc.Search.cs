using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;

using Grpc.Core;

using Microsoft.Data.Sqlite;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Index;
using ShadowBackup.Service.State;

namespace ShadowBackup.Service.Rpc;

/// <summary><c>Snapshots.Search</c>: names across the snapshots the caller may see (ADR 0008), from the index cache (ADR 0012).</summary>
internal sealed partial class SnapshotsRpc
{
    /// <summary>A reply grows to about this size before it is sent (gRPC refuses messages over 4 MiB).</summary>
    private const int ReplyBytes = 512 * 1024;

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task Search(SearchSnapshotsRequest request, IServerStreamWriter<SearchSnapshotsReply> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var cancellationToken = context.CancellationToken;
        if (request.Pattern.Length == 0)
        {
            throw ErrorDetailTrailer.Refusal(StatusCode.InvalidArgument, ServiceMessageCodes.SearchNeedsQuery, "Give a name or a pattern to search for.");
        }

        var pattern = NamePattern.Parse(request.Pattern);
        var from = request.From?.ToDateTimeOffset();
        var to = request.To?.ToDateTimeOffset();
        var everyRepository = request.Repository.Length == 0;
        var registrations = everyRepository
            ? await Registered.ListAsync(cancellationToken).ConfigureAwait(false)
            : [await SnapshotAccess.FindAsync(Registered, request.Repository, cancellationToken).ConfigureAwait(false)];

        var opened = new List<OpenedRepository>();
        var scopes = new List<SnapshotSearch.Scope>();
        var unavailable = new List<string>();
        try
        {
            foreach (var registration in registrations)
            {
                try
                {
                    var repository = await SnapshotAccess.OpenAsync(Registered, registration, cancellationToken).ConfigureAwait(false);
                    opened.Add(repository);
                    var snapshots = await repository.Repository
                        .ListSnapshotsAsync(new SnapshotFilter { Plan = request.Plan.Length > 0 ? request.Plan : null }, cancellationToken)
                        .ConfigureAwait(false);
                    scopes.Add(new SnapshotSearch.Scope(
                        registration.Id,
                        repository.Repository,
                        [.. snapshots.Where(s => SnapshotAccess.CanSee(caller, s) && (from is null || s.Time >= from) && (to is null || s.Time < to))]));
                }
                catch (Exception ex) when (everyRepository && ex is RpcException or RepositoryException)
                {
                    // Searching everything should not fail for an unplugged disk; the reply names what was skipped.
                    unavailable.Add(registration.Name);
                }
                catch (RepositoryException ex)
                {
                    throw SnapshotAccess.ToRpcException(ex);
                }
            }

            var type = request.Type switch
            {
                SnapshotEntryType.File => TreeEntryType.File,
                SnapshotEntryType.Dir => TreeEntryType.Dir,
                SnapshotEntryType.Symlink => TreeEntryType.Symlink,
                SnapshotEntryType.Junction => TreeEntryType.Junction,
                _ => (TreeEntryType?)null,
            };
            var search = new SnapshotSearch(scopes, pattern, type, request.Folder);
            IndexReader? cache;
            try
            {
                cache = IndexCache.Read();
            }
            catch (SqliteException ex)
            {
                LogCacheFailed(Logger, ex);
                IndexCache.ReportFailure();
                cache = null;
            }

            using (cache)
            {
                await SendAsync(search, cache, unavailable, responseStream, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (RepositoryException ex)
        {
            throw SnapshotAccess.ToRpcException(ex);
        }
        finally
        {
            foreach (var repository in opened)
            {
                repository.Dispose();
            }
        }
    }

    private async Task SendAsync(
        SnapshotSearch search, IndexReader? cache, List<string> unavailable, IServerStreamWriter<SearchSnapshotsReply> responseStream, CancellationToken cancellationToken)
    {
        var sent = false;
        var reply = NewReply();
        await foreach (var batch in search.RunAsync(cache, Indexer.Request, cancellationToken).ConfigureAwait(false))
        {
            foreach (var hit in batch)
            {
                reply.Hits.Add(ToContract(hit));
                if (reply.CalculateSize() >= ReplyBytes)
                {
                    await SendReplyAsync().ConfigureAwait(false);
                }
            }

            if (reply.Hits.Count > 0)
            {
                await SendReplyAsync().ConfigureAwait(false);
            }
        }

        if (!sent)
        {
            await SendReplyAsync().ConfigureAwait(false);
        }

        async Task SendReplyAsync()
        {
            reply.IndexBuilding = search.IndexBuilding;
            await responseStream.WriteAsync(reply, cancellationToken).ConfigureAwait(false);
            sent = true;
            reply = NewReply();
        }

        SearchSnapshotsReply NewReply()
        {
            var next = new SearchSnapshotsReply();
            next.UnavailableRepositories.AddRange(unavailable);
            return next;
        }
    }

    private static SearchHit ToContract(SnapshotSearch.Hit hit)
    {
        var contract = new SearchHit
        {
            RepositoryId = hit.RepositoryId.ToString("D"),
            Path = hit.Path,
            Type = ToContract(hit.Occurrences[^1].Type),
        };
        foreach (var occurrence in hit.Occurrences)
        {
            var item = new SearchOccurrence
            {
                SnapshotId = occurrence.Snapshot.Id,
                Time = Timestamp.FromDateTimeOffset(occurrence.Snapshot.Time),
                Type = ToContract(occurrence.Type),
                Mtime = occurrence.Mtime is { } mtime ? Timestamp.FromDateTimeOffset(mtime) : null,
            };
            if (occurrence.Size is { } size)
            {
                item.Size = size;
            }

            contract.Occurrences.Add(item);
        }

        return contract;
    }

    private static SnapshotEntryType ToContract(TreeEntryType type) => type switch
    {
        TreeEntryType.Dir => SnapshotEntryType.Dir,
        TreeEntryType.Symlink => SnapshotEntryType.Symlink,
        TreeEntryType.Junction => SnapshotEntryType.Junction,
        _ => SnapshotEntryType.File,
    };
}
