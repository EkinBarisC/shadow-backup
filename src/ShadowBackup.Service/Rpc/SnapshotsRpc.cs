using Google.Protobuf.WellKnownTypes;

using Grpc.Core;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.State;

using Duration = Google.Protobuf.WellKnownTypes.Duration;

namespace ShadowBackup.Service.Rpc;

/// <summary><c>Snapshots</c>: list and browse a registered repository's snapshots, filtered by owner (ADR 0008).</summary>
internal sealed class SnapshotsRpc(RegisteredRepositories registered) : Contracts.Snapshots.SnapshotsBase
{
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
        var registration = await SnapshotAccess.FindAsync(registered, request.Repository, context.CancellationToken).ConfigureAwait(false);
        using var opened = await SnapshotAccess.OpenAsync(registered, registration, context.CancellationToken).ConfigureAwait(false);

        TreeListing listing;
        try
        {
            var snapshot = await SnapshotAccess.ResolveAsync(opened.Repository, request.Snapshot, caller, context.CancellationToken).ConfigureAwait(false);
            listing = await opened.Repository.ListTreeAsync(
                new TreeListRequest(snapshot.Id) { Path = request.Path.Length > 0 ? request.Path : null, Recursive = request.Recursive },
                context.CancellationToken).ConfigureAwait(false);
        }
        catch (RepositoryException ex)
        {
            throw SnapshotAccess.ToRpcException(ex);
        }

        var reply = new BrowseSnapshotReply { SnapshotId = listing.SnapshotId };
        reply.Entries.AddRange(listing.Entries.Select(ToContract));
        return reply;
    }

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

    private static SnapshotEntry ToContract(TreeEntry entry)
    {
        var contract = new SnapshotEntry
        {
            Path = entry.Path,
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
}
