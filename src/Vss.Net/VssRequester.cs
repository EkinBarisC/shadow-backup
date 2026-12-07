using System.Collections.Concurrent;

using Vss.Net.Interop;

namespace Vss.Net;

/// <summary>
/// Takes VSS shadow copies as a backup requester. Each set is a <b>copy backup</b> (<c>VSS_BT_COPY</c>) with no
/// components selected, so the backup history that other backup software and application writers keep never changes.
/// </summary>
/// <remarks>
/// <para>Creating shadow copies needs an elevated process; otherwise <see cref="VssAccessDeniedException"/> is thrown.</para>
/// <para>
/// Every set is recorded under <see cref="VssRequesterOptions.Name"/> until it is deleted. A recorded set that still
/// exists but was not created by this instance is an <b>orphan</b>, for example left by a run that crashed. Use one
/// instance per program run and call <see cref="DeleteOrphanedSetsAsync"/> at startup.
/// </para>
/// </remarks>
public sealed class VssRequester
{
    private readonly VssRequesterOptions _options;
    private readonly SetJournal _journal;
    private readonly ConcurrentDictionary<Guid, byte> _own = new();

    public VssRequester(VssRequesterOptions? options = null)
    {
        _options = options ?? new VssRequesterOptions();
        if (string.IsNullOrWhiteSpace(_options.Name)
            || _options.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || _options.Name is "." or "..")
        {
            throw new ArgumentException($"The requester name '{_options.Name}' must be usable as a folder name.", nameof(options));
        }

        var root = _options.StateDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Vss.Net");
        _journal = new SetJournal(Path.Combine(root, _options.Name));
    }

    /// <summary>
    /// Takes one shadow copy set covering the volumes of <paramref name="paths"/>, all at the same moment. Any path on
    /// a volume selects it (<c>C:\</c>, <c>C:\Users\me</c>); several paths on one volume share one shadow copy.
    /// </summary>
    /// <param name="paths">Fully qualified paths; at least one.</param>
    /// <param name="cancellationToken">Cancels the pending VSS operation; a cancelled set is deleted before this throws.</param>
    /// <exception cref="ArgumentException">No paths, or a path that is not fully qualified.</exception>
    /// <exception cref="IOException">A path is not on a mounted local volume.</exception>
    /// <exception cref="VssException">VSS failed; a subclass says why when it is a common cause.</exception>
    /// <exception cref="VssSnapshotInProgressException">
    /// Another shadow copy was still being created after <see cref="VssRequesterOptions.SnapshotInProgressWait"/>.
    /// </exception>
    public async Task<VssSnapshotSet> CreateSnapshotSetAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var list = paths.ToList();
        if (list.Count == 0)
        {
            throw new ArgumentException("A snapshot set needs at least one path.", nameof(paths));
        }

        foreach (var path in list)
        {
            if (!Path.IsPathFullyQualified(path))
            {
                throw new ArgumentException($"'{path}' is not a fully qualified path.", nameof(paths));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var volumeNames = list
            .Select(path => Volumes.VolumeNameOf(Volumes.MountPointOf(Path.GetFullPath(path))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // VSS takes one shadow copy at a time: while another program (or another run) is taking one, wait and retry,
        // with growing, jittered waits so that requesters which collided do not retry in step.
        var deadline = DateTime.UtcNow + _options.SnapshotInProgressWait;
        var delay = TimeSpan.FromMilliseconds(500);
        while (true)
        {
            try
            {
                // VSS calls block and the COM object lives in the MTA: run the flow on the thread pool.
                return await Task.Run(() => CreateAsync(volumeNames, cancellationToken), CancellationToken.None).ConfigureAwait(false);
            }
            catch (VssSnapshotInProgressException) when (DateTime.UtcNow + delay < deadline)
            {
                await Task.Delay(delay * (0.5 + Random.Shared.NextDouble()), cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(8).Ticks));
            }
        }
    }

    /// <summary>The sets recorded under this requester's name that still exist and are not held by this instance.</summary>
    public Task<IReadOnlyList<VssOrphanedSet>> GetOrphanedSetsAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<VssOrphanedSet>>(() => FindOrphans(cancellationToken), cancellationToken);

    /// <summary>Deletes the orphaned sets (see <see cref="GetOrphanedSetsAsync"/>).</summary>
    /// <returns>How many sets were deleted.</returns>
    public Task<int> DeleteOrphanedSetsAsync(CancellationToken cancellationToken = default) =>
        Task.Run(
            () =>
            {
                var orphans = FindOrphans(cancellationToken);
                if (orphans.Count == 0)
                {
                    return 0;
                }

                using var session = BackupSession.Open(VssNative.ContextAll, _options.PollInterval);
                foreach (var orphan in orphans)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    VssErrors.ThrowIfFailed(session.DeleteSet(orphan.Id), "DeleteSnapshots");
                    _journal.Remove(orphan.Id);
                }

                return orphans.Count;
            },
            cancellationToken);

    /// <summary>Deletes a set this instance created. Never throws: a set that cannot be deleted stays recorded as an orphan.</summary>
    internal void Delete(BackupSession session, Guid setId)
    {
        try
        {
            session.TryBackupComplete();
            if (session.DeleteSet(setId) >= 0)
            {
                _journal.Remove(setId);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            // Releasing the session still auto-releases backup-context shadow copies; orphan cleanup prunes the record.
        }
        finally
        {
            session.Dispose();
            _own.TryRemove(setId, out _);
        }
    }

    private async Task<VssSnapshotSet> CreateAsync(List<string> volumeNames, CancellationToken cancellationToken)
    {
        var session = BackupSession.Open(VssNative.ContextBackup, _options.PollInterval);
        var setId = Guid.Empty;
        try
        {
            await session.GatherWriterMetadataAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            setId = session.StartSnapshotSet();
            _own.TryAdd(setId, 0);
            _journal.Record(setId);

            var snapshotIds = volumeNames.Select(session.AddToSnapshotSet).ToList();
            session.SetCopyBackupState();
            await session.PrepareForBackupAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await session.DoSnapshotSetAsync(cancellationToken).ConfigureAwait(false);

            var snapshots = snapshotIds.Select(session.GetSnapshotProperties).ToList();
            return new VssSnapshotSet(this, session, setId, snapshots);
        }
        catch
        {
            if (setId == Guid.Empty)
            {
                session.Dispose();
            }
            else
            {
                session.TryAbortBackup();
                Delete(session, setId);
            }

            throw;
        }
    }

    private List<VssOrphanedSet> FindOrphans(CancellationToken cancellationToken)
    {
        var recorded = _journal.List().Where(id => !_own.ContainsKey(id)).ToList();
        if (recorded.Count == 0)
        {
            return [];
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var session = BackupSession.Open(VssNative.ContextAll, _options.PollInterval);
        var existing = session.QuerySnapshots().ToLookup(found => found.SetId);
        var orphans = new List<VssOrphanedSet>();
        foreach (var setId in recorded)
        {
            var snapshots = existing[setId].Select(found => found.Snapshot).ToList();
            if (snapshots.Count == 0)
            {
                // VSS already released it (backup-context sets go when their requester process does).
                _journal.Remove(setId);
                continue;
            }

            orphans.Add(new VssOrphanedSet(setId, [.. snapshots.Select(s => s.VolumeName)], snapshots.Min(s => s.CreatedAt)));
        }

        return orphans;
    }
}
