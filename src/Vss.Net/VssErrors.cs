using System.Collections.Frozen;

namespace Vss.Net;

/// <summary>The VSS and COM error codes a requester meets, with their <c>vsserror.h</c> names and meanings.</summary>
internal static class VssErrors
{
    public const int AccessDenied = unchecked((int)0x80070005);
    public const int ObjectNotFound = unchecked((int)0x80042308);
    public const int Unexpected = unchecked((int)0x80042302);

    private static readonly FrozenDictionary<int, (string Name, string Meaning)> Known = new Dictionary<int, (string, string)>
    {
        [AccessDenied] = ("E_ACCESSDENIED", "the process must run elevated, as an administrator or a backup operator."),
        [unchecked((int)0x80070057)] = ("E_INVALIDARG", "a parameter is not valid."),
        [unchecked((int)0x8007000E)] = ("E_OUTOFMEMORY", "out of memory."),
        [unchecked((int)0x80004005)] = ("E_FAIL", "unspecified failure."),
        [unchecked((int)0x80042301)] = ("VSS_E_BAD_STATE", "the call is not valid in the current state of the requester flow."),
        [unchecked((int)0x80042302)] = ("VSS_E_UNEXPECTED", "VSS reported an unexpected error; see the Application event log."),
        [unchecked((int)0x80042306)] = ("VSS_E_PROVIDER_VETO", "the shadow copy provider refused the operation; see the Application event log."),
        [ObjectNotFound] = ("VSS_E_OBJECT_NOT_FOUND", "the volume or shadow copy was not found."),
        [unchecked((int)0x8004230C)] = ("VSS_E_VOLUME_NOT_SUPPORTED", "shadow copies are not supported on this volume."),
        [unchecked((int)0x8004230E)] = ("VSS_E_VOLUME_NOT_SUPPORTED_BY_PROVIDER", "the provider does not support this volume."),
        [unchecked((int)0x8004230F)] = ("VSS_E_UNEXPECTED_PROVIDER_ERROR", "the shadow copy provider failed unexpectedly."),
        [unchecked((int)0x80042312)] = ("VSS_E_MAXIMUM_NUMBER_OF_VOLUMES_REACHED", "the set has more volumes than VSS allows."),
        [unchecked((int)0x80042313)] = ("VSS_E_FLUSH_WRITES_TIMEOUT", "the system could not flush I/O writes in time; retry when the disk is less busy."),
        [unchecked((int)0x80042314)] = ("VSS_E_HOLD_WRITES_TIMEOUT", "the system could not hold I/O writes in time; retry when the disk is less busy."),
        [unchecked((int)0x80042315)] = ("VSS_E_UNEXPECTED_WRITER_ERROR", "a writer failed unexpectedly."),
        [unchecked((int)0x80042316)] = ("VSS_E_SNAPSHOT_SET_IN_PROGRESS", "another shadow copy is being created; retry later."),
        [unchecked((int)0x80042317)] = ("VSS_E_MAXIMUM_NUMBER_OF_SNAPSHOTS_REACHED", "the volume has the maximum number of shadow copies."),
        [unchecked((int)0x80042318)] = ("VSS_E_WRITER_INFRASTRUCTURE", "the writer infrastructure is not working; check that the VSS service runs."),
        [unchecked((int)0x80042319)] = ("VSS_E_WRITER_NOT_RESPONDING", "a writer did not respond."),
        [unchecked((int)0x8004231B)] = ("VSS_E_UNSUPPORTED_CONTEXT", "the provider does not support the shadow copy context."),
        [unchecked((int)0x8004231D)] = ("VSS_E_VOLUME_IN_USE", "the volume is in use by another operation."),
        [unchecked((int)0x8004231E)] = ("VSS_E_MAXIMUM_DIFFAREA_ASSOCIATIONS_REACHED", "the maximum number of shadow storage associations was reached."),
        [unchecked((int)0x8004231F)] = ("VSS_E_INSUFFICIENT_STORAGE", "there is not enough shadow storage space on the volume."),
        [unchecked((int)0x80042327)] = ("VSS_E_REBOOT_REQUIRED", "a reboot is required before shadow copies can be made."),
        [unchecked((int)0x80042328)] = ("VSS_E_TRANSACTION_FREEZE_TIMEOUT", "the kernel transaction manager could not freeze in time."),
        [unchecked((int)0x80042329)] = ("VSS_E_TRANSACTION_THAW_TIMEOUT", "the kernel transaction manager could not thaw in time."),
        [unchecked((int)0x8004232D)] = ("VSS_E_VOLUME_NOT_LOCAL", "the volume is not local to this computer."),
        [unchecked((int)0x8004232F)] = ("VSS_E_NOT_SUPPORTED", "the operation is not supported."),
        [unchecked((int)0x80042336)] = ("VSS_E_WRITERERROR_PARTIAL_FAILURE", "a writer failed for some of its components."),
        [unchecked((int)0x800423F0)] = ("VSS_E_WRITERERROR_INCONSISTENTSNAPSHOT", "a writer found the shadow copy inconsistent."),
        [unchecked((int)0x800423F1)] = ("VSS_E_WRITERERROR_OUTOFRESOURCES", "a writer ran out of resources."),
        [unchecked((int)0x800423F2)] = ("VSS_E_WRITERERROR_TIMEOUT", "a writer timed out between freeze and thaw."),
        [unchecked((int)0x800423F3)] = ("VSS_E_WRITERERROR_RETRYABLE", "a writer failed with an error that may go away on retry."),
        [unchecked((int)0x800423F4)] = ("VSS_E_WRITERERROR_NONRETRYABLE", "a writer failed with an error that will not go away on retry."),
        [unchecked((int)0x80042409)] = ("VSS_E_WRITER_STATUS_NOT_AVAILABLE", "the writer status is not available."),
        [unchecked((int)0x80042417)] = ("VSS_E_FSS_TIMEOUT", "a file share shadow copy timed out."),
    }.ToFrozenDictionary();

    public static string NameOf(int hresult) => Known.TryGetValue(hresult, out var known) ? known.Name : $"0x{hresult:X8}";

    public static string MeaningOf(int hresult) => Known.TryGetValue(hresult, out var known) ? known.Meaning : "unknown error.";

    public static bool IsWriterError(int hresult) =>
        hresult is unchecked((int)0x80042315) or unchecked((int)0x80042318) or unchecked((int)0x80042319) or unchecked((int)0x80042336)
            || (hresult >= unchecked((int)0x800423F0) && hresult <= unchecked((int)0x800423F4));

    public static void ThrowIfFailed(int hresult, string operation)
    {
        if (hresult < 0)
        {
            throw Create(hresult, operation, []);
        }
    }

    /// <summary>The typed exception for <paramref name="hresult"/>.</summary>
    public static VssException Create(int hresult, string operation, IReadOnlyList<VssWriterFailure> failedWriters) => hresult switch
    {
        AccessDenied => new VssAccessDeniedException(hresult, operation),
        unchecked((int)0x8004230C) or unchecked((int)0x8004230E) or unchecked((int)0x8004232D) => new VssVolumeNotSupportedException(hresult, operation),
        unchecked((int)0x80042316) => new VssSnapshotInProgressException(hresult, operation),
        _ when failedWriters.Count > 0 || IsWriterError(hresult) => new VssWriterException(hresult, operation, failedWriters),
        _ => new VssException(hresult, operation, failedWriters),
    };
}
