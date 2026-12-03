using Grpc.Core;

using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Runs;
using ShadowBackup.Service.State;

namespace ShadowBackup.Service.Rpc;

/// <summary>
/// Which snapshots a caller may see and use (ADR 0008): their own, or every snapshot for an administrator. A snapshot
/// without an owner (taken before M2 or in offline mode) is an administrator's only, so unowned data never reaches
/// every user. Also opens registered repositories for a call, turning failures into RPC errors with the run messages.
/// </summary>
internal static class SnapshotAccess
{
    private const int FullIdLength = 64;

    /// <summary>Whether <paramref name="caller"/> may see <paramref name="snapshot"/>.</summary>
    public static bool CanSee(Caller caller, SnapshotInfo snapshot) =>
        caller.IsAdministrator || (snapshot.OwnerSid is { } owner && string.Equals(owner, caller.Sid.Value, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The snapshot a full ID or a unique prefix names. A prefix is matched only among the snapshots the caller may see,
    /// so other accounts' snapshots neither match nor make a prefix ambiguous; a full ID of a snapshot the caller may not
    /// see is refused with a permission error (logged by the interceptor).
    /// </summary>
    /// <exception cref="RpcException">NotFound with the M1 message, or PermissionDenied.</exception>
    public static async Task<SnapshotInfo> ResolveAsync(Repository repository, string idOrPrefix, Caller caller, CancellationToken cancellationToken)
    {
        if (!IsIdText(idOrPrefix))
        {
            throw NotFound($"'{idOrPrefix}' is not a snapshot ID.");
        }

        return Resolve(await repository.ListSnapshotsAsync(cancellationToken: cancellationToken).ConfigureAwait(false), idOrPrefix, caller);
    }

    /// <summary><see cref="ResolveAsync"/> among <paramref name="snapshots"/>, every snapshot of the repository.</summary>
    /// <exception cref="RpcException">NotFound with the M1 message, or PermissionDenied.</exception>
    public static SnapshotInfo Resolve(IReadOnlyList<SnapshotInfo> snapshots, string idOrPrefix, Caller caller)
    {
        var text = idOrPrefix.Trim().ToLowerInvariant();
        if (!IsIdText(idOrPrefix))
        {
            throw NotFound($"'{idOrPrefix}' is not a snapshot ID.");
        }

        if (text.Length == FullIdLength && snapshots.FirstOrDefault(snapshot => snapshot.Id == text) is { } exact)
        {
            Demand(caller, exact);
            return exact;
        }

        var matches = snapshots.Where(snapshot => CanSee(caller, snapshot) && snapshot.Id.StartsWith(text, StringComparison.Ordinal)).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw NotFound($"No snapshot matches '{idOrPrefix}'."),
            _ => throw NotFound($"'{idOrPrefix}' matches {matches.Count} snapshots; give more characters."),
        };
    }

    private static bool IsIdText(string idOrPrefix) => idOrPrefix.Trim() is { Length: > 0 } text && text.All(char.IsAsciiHexDigit);

    /// <summary>Opens a registered repository for one call; dispose the result when the call ends.</summary>
    /// <exception cref="RpcException">FailedPrecondition saying why it cannot be opened (forgotten key, unreachable share, ...).</exception>
    public static async Task<OpenedRepository> OpenAsync(RegisteredRepositories registered, RepositoryRegistration registration, CancellationToken cancellationToken)
    {
        try
        {
            return await registered.OpenAsync(registration, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (RunCoordinator.ExpectedFailure(ex, registration) is { } message)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, message));
        }
    }

    /// <summary>A failure of a repository operation inside a call, as the RPC error the CLI prints like M1.</summary>
    public static RpcException ToRpcException(RepositoryException exception) => exception.Error switch
    {
        RepositoryError.SnapshotNotFound or RepositoryError.PathNotFound => NotFound(exception.Message),
        _ => new RpcException(new Status(StatusCode.FailedPrecondition, exception.Message)),
    };

    /// <summary>The registration <paramref name="nameOrId"/> names.</summary>
    /// <exception cref="RpcException">NotFound.</exception>
    public static async Task<RepositoryRegistration> FindAsync(RegisteredRepositories registered, string nameOrId, CancellationToken cancellationToken) =>
        await registered.FindAsync(nameOrId, cancellationToken).ConfigureAwait(false)
            ?? throw NotFound($"No repository named '{nameOrId}' is registered with the service.");

    private static void Demand(Caller caller, SnapshotInfo snapshot)
    {
        var resource = $"snapshot {snapshot.Id[..8]}";
        if (snapshot.OwnerSid is { } owner)
        {
            caller.DemandOwnerOrAdministrator(owner, resource);
        }
        else if (!caller.IsAdministrator)
        {
            throw new RpcException(new Status(
                StatusCode.PermissionDenied,
                $"Permission denied: {resource} has no owner (it was taken offline or before the service managed backups). Only an administrator may use it."));
        }
    }

    private static RpcException NotFound(string message) => new(new Status(StatusCode.NotFound, message));
}
