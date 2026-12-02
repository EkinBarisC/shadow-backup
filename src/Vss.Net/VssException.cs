namespace Vss.Net;

/// <summary>
/// A VSS call failed. <see cref="Exception.HResult"/> is the VSS (or COM) error code, <see cref="ErrorName"/> its
/// symbolic name from <c>vsserror.h</c>, and <see cref="FailedWriters"/> the writers that reported a failure, when
/// VSS could tell.
/// </summary>
public class VssException : Exception
{
    public VssException()
    {
    }

    public VssException(string message)
        : base(message)
    {
    }

    public VssException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public VssException(int hresult, string operation, IReadOnlyList<VssWriterFailure>? failedWriters = null)
        : base(Describe(hresult, operation, failedWriters ?? []))
    {
        HResult = hresult;
        ErrorName = VssErrors.NameOf(hresult);
        Operation = operation;
        FailedWriters = failedWriters ?? [];
    }

    /// <summary>The symbolic name of <see cref="Exception.HResult"/>, such as <c>VSS_E_INSUFFICIENT_STORAGE</c>.</summary>
    public string ErrorName { get; } = "";

    /// <summary>The step of the requester flow that failed, such as <c>DoSnapshotSet</c>.</summary>
    public string Operation { get; } = "";

    /// <summary>The writers that reported a failure; empty when none did or their status was unavailable.</summary>
    public IReadOnlyList<VssWriterFailure> FailedWriters { get; } = [];

    private static string Describe(int hresult, string operation, IReadOnlyList<VssWriterFailure> failedWriters)
    {
        var message = $"VSS {operation} failed with {VssErrors.NameOf(hresult)} (0x{hresult:X8}): {VssErrors.MeaningOf(hresult)}";
        return failedWriters.Count == 0
            ? message
            : message + " Failed writers: " + string.Join("; ", failedWriters) + ".";
    }
}

/// <summary>The process lacks the rights VSS needs: it must run elevated, as an administrator or backup operator.</summary>
public sealed class VssAccessDeniedException : VssException
{
    public VssAccessDeniedException()
    {
    }

    public VssAccessDeniedException(string message)
        : base(message)
    {
    }

    public VssAccessDeniedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public VssAccessDeniedException(int hresult, string operation)
        : base(hresult, operation)
    {
    }
}

/// <summary>A volume cannot be shadow-copied, for example a network drive or a FAT volume.</summary>
public sealed class VssVolumeNotSupportedException : VssException
{
    public VssVolumeNotSupportedException()
    {
    }

    public VssVolumeNotSupportedException(string message)
        : base(message)
    {
    }

    public VssVolumeNotSupportedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public VssVolumeNotSupportedException(int hresult, string operation)
        : base(hresult, operation)
    {
    }
}

/// <summary>Another shadow copy is being created right now; VSS allows one at a time. Retrying later can succeed.</summary>
public sealed class VssSnapshotInProgressException : VssException
{
    public VssSnapshotInProgressException()
    {
    }

    public VssSnapshotInProgressException(string message)
        : base(message)
    {
    }

    public VssSnapshotInProgressException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public VssSnapshotInProgressException(int hresult, string operation)
        : base(hresult, operation)
    {
    }
}

/// <summary>A VSS writer (an application such as SQL Server or the registry) failed or did not respond.</summary>
public sealed class VssWriterException : VssException
{
    public VssWriterException()
    {
    }

    public VssWriterException(string message)
        : base(message)
    {
    }

    public VssWriterException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public VssWriterException(int hresult, string operation, IReadOnlyList<VssWriterFailure> failedWriters)
        : base(hresult, operation, failedWriters)
    {
    }
}

/// <summary>A writer that reported a failure: its name, its IDs, the state it failed in and its error.</summary>
public sealed record VssWriterFailure(string Name, Guid WriterId, Guid InstanceId, string State, int HResult)
{
    public override string ToString() => $"{Name} ({State}, {VssErrors.NameOf(HResult)})";
}
