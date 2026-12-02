using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Vss.Net.Interop;

/// <summary>
/// <c>IVssBackupComponents</c> from <c>vsbackup.h</c> (Windows SDK 10.0.26100), declared by hand because CsWin32
/// projects VSS either as built-in <c>[ComImport]</c> interop (not trim/AOT-safe) or as raw vtable structs.
/// </summary>
/// <remarks>
/// The vtable order must match the header exactly. Methods this library never calls keep their slot under their
/// real name with no parameters; they are never invoked. Every method returns its HRESULT (<c>PreserveSig</c>) so
/// failures map to typed <see cref="VssException"/>s. <c>bool</c> in the C++ signatures is one byte.
/// </remarks>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("665c1d5f-c218-414d-a05d-7fef5f9d5c86")]
internal partial interface IVssBackupComponents
{
    [PreserveSig] int GetWriterComponentsCount();

    [PreserveSig] int GetWriterComponents();

    [PreserveSig] int InitializeForBackup([MarshalAs(UnmanagedType.BStr)] string? xml);

    [PreserveSig]
    int SetBackupState(
        [MarshalAs(UnmanagedType.U1)] bool selectComponents,
        [MarshalAs(UnmanagedType.U1)] bool backupBootableSystemState,
        VssBackupType backupType,
        [MarshalAs(UnmanagedType.U1)] bool partialFileSupport);

    [PreserveSig] int InitializeForRestore();

    [PreserveSig] int SetRestoreState();

    [PreserveSig] int GatherWriterMetadata(out IVssAsync async);

    [PreserveSig] int GetWriterMetadataCount(out uint writers);

    [PreserveSig] int GetWriterMetadata();

    [PreserveSig] int FreeWriterMetadata();

    [PreserveSig] int AddComponent();

    [PreserveSig] int PrepareForBackup(out IVssAsync async);

    [PreserveSig] int AbortBackup();

    [PreserveSig] int GatherWriterStatus(out IVssAsync async);

    [PreserveSig] int GetWriterStatusCount(out uint writers);

    [PreserveSig] int FreeWriterStatus();

    [PreserveSig]
    int GetWriterStatus(
        uint writer,
        out Guid instanceId,
        out Guid writerId,
        [MarshalAs(UnmanagedType.BStr)] out string? writerName,
        out VssWriterState state,
        out int failure);

    [PreserveSig] int SetBackupSucceeded();

    [PreserveSig] int SetBackupOptions();

    [PreserveSig] int SetSelectedForRestore();

    [PreserveSig] int SetRestoreOptions();

    [PreserveSig] int SetAdditionalRestores();

    [PreserveSig] int SetPreviousBackupStamp();

    [PreserveSig] int SaveAsXML();

    [PreserveSig] int BackupComplete(out IVssAsync async);

    [PreserveSig] int AddAlternativeLocationMapping();

    [PreserveSig] int AddRestoreSubcomponent();

    [PreserveSig] int SetFileRestoreStatus();

    [PreserveSig] int AddNewTarget();

    [PreserveSig] int SetRangesFilePath();

    [PreserveSig] int PreRestore();

    [PreserveSig] int PostRestore();

    [PreserveSig] int SetContext(int context);

    [PreserveSig] int StartSnapshotSet(out Guid snapshotSetId);

    [PreserveSig] int AddToSnapshotSet(string volumeName, Guid providerId, out Guid snapshotId);

    [PreserveSig] int DoSnapshotSet(out IVssAsync async);

    [PreserveSig]
    int DeleteSnapshots(Guid sourceObjectId, VssObjectType sourceObjectType, int forceDelete, out int deletedSnapshots, out Guid nondeletedSnapshotId);

    [PreserveSig] int ImportSnapshots();

    [PreserveSig] int BreakSnapshotSet();

    [PreserveSig] unsafe int GetSnapshotProperties(Guid snapshotId, VssSnapshotProp* properties);

    [PreserveSig]
    int Query(Guid queriedObjectId, VssObjectType queriedObjectType, VssObjectType returnedObjectsType, out IVssEnumObject? enumerator);

    // Further slots (IsVolumeSupported … QueryRevertStatus) follow in the header; nothing after Query is called,
    // so they need no declaration.
}

/// <summary><c>IVssAsync</c> from <c>vss.h</c>: a pending VSS operation.</summary>
[GeneratedComInterface]
[Guid("507C37B4-CF5B-4e95-B0AF-14EB9767467E")]
internal partial interface IVssAsync
{
    [PreserveSig] int Cancel();

    [PreserveSig] int Wait(uint milliseconds);

    [PreserveSig] unsafe int QueryStatus(out int result, int* reserved);
}

/// <summary><c>IVssEnumObject</c> from <c>vss.h</c>: the result of <see cref="IVssBackupComponents.Query"/>.</summary>
[GeneratedComInterface]
[Guid("AE1C7110-2F60-11d3-8A39-00C04F72D8E3")]
internal partial interface IVssEnumObject
{
    [PreserveSig] unsafe int Next(uint count, VssObjectProp* elements, out uint fetched);
}
