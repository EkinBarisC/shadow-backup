using System.Runtime.InteropServices;

using Vss.Net.Interop;

namespace Vss.Net;

/// <summary>
/// One <c>IVssBackupComponents</c> object, initialized for backup in a context: the requester flow steps, with
/// HRESULTs turned into typed exceptions and pending operations awaited with cancellation.
/// </summary>
/// <remarks>Not thread-safe; callers serialize access. Releasing it lets VSS auto-release backup-context shadow copies.</remarks>
internal sealed class BackupSession : IDisposable
{
    private readonly IVssBackupComponents _components;
    private readonly TimeSpan _pollInterval;
    private bool _disposed;

    private BackupSession(IVssBackupComponents components, TimeSpan pollInterval)
    {
        _components = components;
        _pollInterval = pollInterval;
    }

    /// <summary>Creates the components object, initializes it for backup and sets the context.</summary>
    public static BackupSession Open(int context, TimeSpan pollInterval)
    {
        var components = VssNative.CreateBackupComponents();
        try
        {
            VssErrors.ThrowIfFailed(components.InitializeForBackup(null), "InitializeForBackup");
            VssErrors.ThrowIfFailed(components.SetContext(context), "SetContext");
            return new BackupSession(components, pollInterval);
        }
        catch
        {
            VssNative.Release(components);
            throw;
        }
    }

    public async Task GatherWriterMetadataAsync(CancellationToken cancellationToken)
    {
        var hresult = _components.GatherWriterMetadata(out var pending);
        await WaitAsync(hresult, pending, "GatherWriterMetadata", cancellationToken).ConfigureAwait(false);
        // Writer metadata only matters when components are selected; a copy backup of whole volumes selects none.
        _components.FreeWriterMetadata();
    }

    public Guid StartSnapshotSet()
    {
        VssErrors.ThrowIfFailed(_components.StartSnapshotSet(out var setId), "StartSnapshotSet");
        return setId;
    }

    public Guid AddToSnapshotSet(string volumeName)
    {
        VssErrors.ThrowIfFailed(_components.AddToSnapshotSet(volumeName, Guid.Empty, out var snapshotId), "AddToSnapshotSet");
        return snapshotId;
    }

    /// <summary>A copy backup with no components selected, so no writer's backup history changes.</summary>
    public void SetCopyBackupState() =>
        VssErrors.ThrowIfFailed(
            _components.SetBackupState(selectComponents: false, backupBootableSystemState: false, VssBackupType.Copy, partialFileSupport: false),
            "SetBackupState");

    public async Task PrepareForBackupAsync(CancellationToken cancellationToken)
    {
        var hresult = _components.PrepareForBackup(out var pending);
        await WaitAsync(hresult, pending, "PrepareForBackup", cancellationToken).ConfigureAwait(false);
    }

    public async Task DoSnapshotSetAsync(CancellationToken cancellationToken)
    {
        var hresult = _components.DoSnapshotSet(out var pending);
        await WaitAsync(hresult, pending, "DoSnapshotSet", cancellationToken).ConfigureAwait(false);
    }

    public unsafe VssSnapshot GetSnapshotProperties(Guid snapshotId)
    {
        VssSnapshotProp properties;
        VssErrors.ThrowIfFailed(_components.GetSnapshotProperties(snapshotId, &properties), "GetSnapshotProperties");
        try
        {
            return ToSnapshot(properties);
        }
        finally
        {
            VssNative.FreeSnapshotProperties(&properties);
        }
    }

    /// <summary>Tells writers the backup is over. Best effort: the set is deleted either way.</summary>
    public void TryBackupComplete()
    {
        try
        {
            if (_components.BackupComplete(out var pending) >= 0)
            {
                WaitAndRelease(pending);
            }
        }
        catch (Exception ex) when (ex is COMException or VssException)
        {
            // Writers fall back to an aborted backup when the components object is released.
        }
    }

    /// <summary>Best effort after a failure in the requester flow.</summary>
    public void TryAbortBackup() => _components.AbortBackup();

    /// <summary>Deletes every shadow copy in a set. A set that no longer exists counts as deleted.</summary>
    /// <returns>The HRESULT; negative when the set could not be deleted.</returns>
    public int DeleteSet(Guid setId)
    {
        var hresult = _components.DeleteSnapshots(setId, VssObjectType.SnapshotSet, forceDelete: 1, out _, out _);
        return hresult == VssErrors.ObjectNotFound ? 0 : hresult;
    }

    /// <summary>Every shadow copy visible in this session's context, with its set.</summary>
    public unsafe List<(Guid SetId, VssSnapshot Snapshot)> QuerySnapshots()
    {
        var found = new List<(Guid, VssSnapshot)>();
        var hresult = _components.Query(Guid.Empty, VssObjectType.None, VssObjectType.Snapshot, out var enumerator);
        if (hresult == VssErrors.ObjectNotFound || enumerator is null)
        {
            return found;
        }

        try
        {
            VssErrors.ThrowIfFailed(hresult, "Query");
            while (true)
            {
                VssObjectProp element;
                hresult = enumerator.Next(1, &element, out var fetched);
                VssErrors.ThrowIfFailed(hresult, "Query");
                if (fetched == 0)
                {
                    return found;
                }

                if (element.Type == VssObjectType.Snapshot)
                {
                    try
                    {
                        found.Add((element.Snapshot.SnapshotSetId, ToSnapshot(element.Snapshot)));
                    }
                    finally
                    {
                        VssNative.FreeSnapshotProperties(&element.Snapshot);
                    }
                }
            }
        }
        finally
        {
            VssNative.Release(enumerator);
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            VssNative.Release(_components);
        }
    }

    private static VssSnapshot ToSnapshot(in VssSnapshotProp properties) => new(
        properties.SnapshotId,
        Marshal.PtrToStringUni(properties.OriginalVolumeName) ?? "",
        Marshal.PtrToStringUni(properties.SnapshotDeviceObject) ?? "",
        properties.CreationTimestamp > 0
            ? new DateTimeOffset(DateTime.FromFileTimeUtc(properties.CreationTimestamp))
            : DateTimeOffset.MinValue);

    /// <summary>Polls a pending operation until it finishes; on cancellation asks VSS to cancel it and waits for that.</summary>
    private async Task WaitAsync(int hresult, IVssAsync? pending, string operation, CancellationToken cancellationToken)
    {
        if (hresult < 0 || pending is null)
        {
            throw Failure(hresult < 0 ? hresult : VssErrors.Unexpected, operation, gatherWriters: false);
        }

        try
        {
            while (true)
            {
                var status = QueryStatus(pending, operation);
                if (status != VssNative.AsyncPending)
                {
                    if (status == VssNative.AsyncCancelled)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    if (status < 0)
                    {
                        throw Failure(status, operation, gatherWriters: true);
                    }

                    return;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    pending.Cancel();
                    pending.Wait(uint.MaxValue);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                await Task.Delay(_pollInterval, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            VssNative.Release(pending);
        }
    }

    private static unsafe int QueryStatus(IVssAsync pending, string operation)
    {
        VssErrors.ThrowIfFailed(pending.QueryStatus(out var status, null), operation);
        return status;
    }

    /// <summary>Waits for a pending operation on this thread and releases it.</summary>
    private static void WaitAndRelease(IVssAsync pending)
    {
        try
        {
            pending.Wait(uint.MaxValue);
        }
        finally
        {
            VssNative.Release(pending);
        }
    }

    private VssException Failure(int hresult, string operation, bool gatherWriters) =>
        VssErrors.Create(hresult, operation, gatherWriters ? FailedWriters() : []);

    /// <summary>The writers in a failed state, or none when VSS cannot report their status.</summary>
    private List<VssWriterFailure> FailedWriters()
    {
        var failed = new List<VssWriterFailure>();
        try
        {
            if (_components.GatherWriterStatus(out var pending) < 0)
            {
                return failed;
            }

            WaitAndRelease(pending);
            if (_components.GetWriterStatusCount(out var count) < 0)
            {
                return failed;
            }

            for (uint i = 0; i < count; i++)
            {
                if (_components.GetWriterStatus(i, out var instanceId, out var writerId, out var name, out var state, out var failure) >= 0
                    && (state >= VssWriterState.FailedAtIdentify || failure < 0))
                {
                    failed.Add(new VssWriterFailure(name ?? writerId.ToString(), writerId, instanceId, state.ToString(), failure));
                }
            }

            _components.FreeWriterStatus();
        }
        catch (COMException)
        {
            // The status is a diagnostic extra; the original failure is what gets reported.
        }

        return failed;
    }
}
