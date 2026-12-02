using ShadowBackup.Crypto;
using ShadowBackup.Format;
using ShadowBackup.Storage;

namespace ShadowBackup.Snapshots;

/// <summary>Writes, finds and reads snapshot objects (<c>snapshots/&lt;id&gt;</c>, docs/format.md §11).</summary>
internal sealed class SnapshotStore(IStorageBackend backend, RepositoryKeys keys)
{
    /// <summary>
    /// Writes a snapshot and returns its ID. Callers write it only after every pack and index it references is durable;
    /// this is the moment the snapshot becomes visible.
    /// </summary>
    public async Task<string> WriteAsync(SnapshotDocument snapshot, CancellationToken cancellationToken)
    {
        var stored = SealedDocument.Seal(keys.EncKey, ObjectType.Snapshot, snapshot, FormatJson.Default.SnapshotDocument);
        var id = RepositoryLayout.ContentId(stored);
        await backend.PutIfAbsentAsync(RepositoryLayout.SnapshotName(id), stored, cancellationToken).ConfigureAwait(false);
        return id;
    }

    /// <summary>Resolves a full snapshot ID or a unique prefix of one.</summary>
    /// <exception cref="RepositoryException"><see cref="RepositoryError.SnapshotNotFound"/> if none or several snapshots match.</exception>
    public async Task<string> ResolveAsync(string idOrPrefix, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(idOrPrefix);
        if (idOrPrefix.Length == 0 || !idOrPrefix.All(char.IsAsciiHexDigit))
        {
            throw new RepositoryException(RepositoryError.SnapshotNotFound, $"'{idOrPrefix}' is not a snapshot ID.");
        }

        var matches = new List<string>();
        await foreach (var name in backend.ListAsync(RepositoryLayout.SnapshotName(idOrPrefix.ToLowerInvariant()), cancellationToken).ConfigureAwait(false))
        {
            matches.Add(name[RepositoryLayout.SnapshotsPrefix.Length..]);
        }

        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new RepositoryException(RepositoryError.SnapshotNotFound, $"No snapshot matches '{idOrPrefix}'."),
            _ => throw new RepositoryException(RepositoryError.SnapshotNotFound, $"'{idOrPrefix}' matches {matches.Count} snapshots; give more characters."),
        };
    }

    /// <summary>Reads every snapshot in the repository, in ID order.</summary>
    public async Task<List<(string Id, SnapshotDocument Snapshot)>> ReadAllAsync(CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        await foreach (var name in backend.ListAsync(RepositoryLayout.SnapshotsPrefix, cancellationToken).ConfigureAwait(false))
        {
            ids.Add(name[RepositoryLayout.SnapshotsPrefix.Length..]);
        }

        var snapshots = new List<(string, SnapshotDocument)>(ids.Count);
        foreach (var id in ids)
        {
            snapshots.Add((id, await ReadAsync(id, cancellationToken).ConfigureAwait(false)));
        }

        return snapshots;
    }

    /// <summary>
    /// The Parent snapshot (docs/format.md §13.1): the latest snapshot of the same Plan, or for a manual backup
    /// (<paramref name="plan"/> is <see langword="null"/>) the latest one from the same host with the same source paths.
    /// <see langword="null"/> if there is none.
    /// </summary>
    public async Task<(string Id, SnapshotDocument Snapshot)?> FindParentAsync(
        Guid? plan, string host, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        (string Id, SnapshotDocument Snapshot)? latest = null;
        foreach (var (id, snapshot) in await ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            var samePlan = plan is { } planId
                ? snapshot.Plan?.Id == planId
                : string.Equals(snapshot.Host, host, StringComparison.OrdinalIgnoreCase)
                    && snapshot.Paths.SequenceEqual(paths, StringComparer.OrdinalIgnoreCase);
            if (samePlan && (latest is null || snapshot.Time > latest.Value.Snapshot.Time))
            {
                latest = (id, snapshot);
            }
        }

        return latest;
    }

    public async Task<SnapshotDocument> ReadAsync(string id, CancellationToken cancellationToken)
    {
        var name = RepositoryLayout.SnapshotName(id);
        byte[] stored;
        try
        {
            stored = await backend.GetAsync(name, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageObjectNotFoundException ex)
        {
            throw new RepositoryException(RepositoryError.SnapshotNotFound, $"Snapshot {id} does not exist.", ex);
        }

        return SealedDocument.Open(name, keys.EncKey, ObjectType.Snapshot, stored, FormatJson.Default.SnapshotDocument);
    }
}
