using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Vss.Net.Interop;

internal enum VssBackupType
{
    Copy = 5, // VSS_BT_COPY
}

internal enum VssObjectType
{
    None = 1, // VSS_OBJECT_NONE
    SnapshotSet = 2, // VSS_OBJECT_SNAPSHOT_SET
    Snapshot = 3, // VSS_OBJECT_SNAPSHOT
}

/// <summary><c>VSS_WRITER_STATE</c>.</summary>
internal enum VssWriterState
{
    Unknown = 0,
    Stable = 1,
    WaitingForFreeze = 2,
    WaitingForThaw = 3,
    WaitingForPostSnapshot = 4,
    WaitingForBackupComplete = 5,
    FailedAtIdentify = 6,
    FailedAtPrepareBackup = 7,
    FailedAtPrepareSnapshot = 8,
    FailedAtFreeze = 9,
    FailedAtThaw = 10,
    FailedAtPostSnapshot = 11,
    FailedAtBackupComplete = 12,
    FailedAtPreRestore = 13,
    FailedAtPostRestore = 14,
    FailedAtBackupShutdown = 15,
}

/// <summary><c>VSS_SNAPSHOT_PROP</c> from <c>vss.h</c>. Its strings belong to VSS until <see cref="VssNative.FreeSnapshotProperties"/>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VssSnapshotProp
{
    public Guid SnapshotId;
    public Guid SnapshotSetId;
    public int SnapshotsCount;
    public nint SnapshotDeviceObject;
    public nint OriginalVolumeName;
    public nint OriginatingMachine;
    public nint ServiceMachine;
    public nint ExposedName;
    public nint ExposedPath;
    public Guid ProviderId;
    public int SnapshotAttributes;
    public long CreationTimestamp;
    public int Status;
}

/// <summary>
/// <c>VSS_OBJECT_PROP</c>: a type tag and a union of <c>VSS_SNAPSHOT_PROP</c> and the smaller
/// <c>VSS_PROVIDER_PROP</c>, so the snapshot arm alone gives the right size and offset.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VssObjectProp
{
    public VssObjectType Type;
    public VssSnapshotProp Snapshot;
}

internal static partial class VssNative
{
    /// <summary>The VSS service context for backups: non-persistent, auto-released, writers involved.</summary>
    public const int ContextBackup = 0; // VSS_CTX_BACKUP

    /// <summary>Every context; used to query and delete sets whatever context created them.</summary>
    public const int ContextAll = unchecked((int)0xffffffff); // VSS_CTX_ALL

    public const int SFalse = 1;
    public const int AsyncPending = 0x00042309; // VSS_S_ASYNC_PENDING
    public const int AsyncFinished = 0x0004230A; // VSS_S_ASYNC_FINISHED
    public const int AsyncCancelled = 0x0004230B; // VSS_S_ASYNC_CANCELLED

    private static readonly StrategyBasedComWrappers ComWrappers = new();

    /// <summary>
    /// Creates a backup components object. The caller owns it and must <see cref="Release"/> it: releasing it is
    /// what lets VSS auto-release snapshots made in the backup context.
    /// </summary>
    public static IVssBackupComponents CreateBackupComponents()
    {
        VssErrors.ThrowIfFailed(CreateVssBackupComponentsInternal(out var pointer), "CreateVssBackupComponents");
        try
        {
            return (IVssBackupComponents)ComWrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(pointer);
        }
    }

    /// <summary>Releases the native object now instead of when the garbage collector gets to it.</summary>
    public static void Release(object comObject)
    {
        if (comObject is ComObject com)
        {
            com.FinalRelease();
        }
    }

    public static unsafe void FreeSnapshotProperties(VssSnapshotProp* properties) => VssFreeSnapshotPropertiesInternal(properties);

    [LibraryImport("vssapi.dll")]
    private static partial int CreateVssBackupComponentsInternal(out nint backupComponents);

    [LibraryImport("vssapi.dll")]
    private static unsafe partial void VssFreeSnapshotPropertiesInternal(VssSnapshotProp* properties);
}
