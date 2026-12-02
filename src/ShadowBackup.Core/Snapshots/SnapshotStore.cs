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

    /// <summary>
    /// The Parent snapshot for a backup of <paramref name="paths"/> on <paramref name="host"/>: the latest snapshot with the
    /// same host and the same source paths (until plans exist, the sources identify the plan). <see langword="null"/> if none.
    /// </summary>
    public async Task<(string Id, SnapshotDocument Snapshot)?> FindParentAsync(string host, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        (string Id, SnapshotDocument Snapshot)? latest = null;
        var names = new List<string>();
        await foreach (var name in backend.ListAsync(RepositoryLayout.SnapshotsPrefix, cancellationToken).ConfigureAwait(false))
        {
            names.Add(name);
        }

        foreach (var name in names)
        {
            var id = name[RepositoryLayout.SnapshotsPrefix.Length..];
            var snapshot = await ReadAsync(id, cancellationToken).ConfigureAwait(false);
            if (string.Equals(snapshot.Host, host, StringComparison.OrdinalIgnoreCase)
                && snapshot.Paths.SequenceEqual(paths, StringComparer.OrdinalIgnoreCase)
                && (latest is null || snapshot.Time > latest.Value.Snapshot.Time))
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
