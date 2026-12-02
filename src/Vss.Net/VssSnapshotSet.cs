using System.Diagnostics.CodeAnalysis;

namespace Vss.Net;

/// <summary>
/// A shadow copy set taken at one moment for one or more volumes. Read files through <see cref="MapPath"/>;
/// disposing deletes every shadow copy in the set.
/// </summary>
public sealed class VssSnapshotSet : IDisposable, IAsyncDisposable
{
    private readonly VssRequester _requester;
    private readonly BackupSession _session;
    private readonly Lock _gate = new();
    private bool _disposed;

    internal VssSnapshotSet(VssRequester requester, BackupSession session, Guid id, IReadOnlyList<VssSnapshot> snapshots)
    {
        _requester = requester;
        _session = session;
        Id = id;
        Snapshots = snapshots;
    }

    /// <summary>The VSS snapshot set ID.</summary>
    public Guid Id { get; }

    /// <summary>One shadow copy per covered volume.</summary>
    public IReadOnlyList<VssSnapshot> Snapshots { get; }

    /// <summary>
    /// The path of <paramref name="path"/> inside the shadow copy of its volume, such as
    /// <c>\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy7\Users\me\file.txt</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The path is not fully qualified or its volume is not in this set.</exception>
    public string MapPath(string path) =>
        TryMapPath(path, out var mapped)
            ? mapped
            : throw new ArgumentException($"'{path}' is not on a volume in this snapshot set.", nameof(path));

    /// <summary>Like <see cref="MapPath"/>, returning <see langword="false"/> when the path's volume is not in this set.</summary>
    public bool TryMapPath(string path, [NotNullWhen(true)] out string? snapshotPath)
    {
        ArgumentNullException.ThrowIfNull(path);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException($"'{path}' is not a fully qualified path.", nameof(path));
        }

        var fullPath = Path.GetFullPath(path);
        var mountPoint = Volumes.MountPointOf(fullPath);
        var volumeName = Volumes.VolumeNameOf(mountPoint);
        foreach (var snapshot in Snapshots)
        {
            if (string.Equals(snapshot.VolumeName, volumeName, StringComparison.OrdinalIgnoreCase))
            {
                var relative = fullPath.Length > mountPoint.Length ? fullPath[mountPoint.Length..] : "";
                snapshotPath = snapshot.DeviceObject.TrimEnd('\\') + '\\' + relative;
                return true;
            }
        }

        snapshotPath = null;
        return false;
    }

    /// <summary>Deletes the set. Never throws; a set that cannot be deleted is left for orphan cleanup.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            // The components object lives in the MTA; don't call it from a UI thread.
            Task.Run(() => _requester.Delete(_session, Id)).GetAwaiter().GetResult();
        }
        else
        {
            _requester.Delete(_session, Id);
        }
    }

    /// <summary>Deletes the set on the thread pool. Never throws.</summary>
    public async ValueTask DisposeAsync() => await Task.Run(Dispose).ConfigureAwait(false);
}
