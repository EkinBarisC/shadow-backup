namespace ShadowBackup;

/// <summary>An expected failure of a Repository operation. <see cref="Error"/> says which one.</summary>
public sealed class RepositoryException : Exception
{
    public RepositoryException()
    {
    }

    public RepositoryException(string message)
        : base(message)
    {
    }

    public RepositoryException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public RepositoryException(RepositoryError error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }

    public RepositoryError Error { get; }

    /// <summary>The stable code of the message (<see cref="ErrorCodes"/>), for a client to show it in its user's language; <see langword="null"/> for none.</summary>
    public string? Code { get; init; }

    /// <summary>The values the message names, for <see cref="Code"/>'s texts.</summary>
    public IReadOnlyList<string> Args { get; init; } = [];
}

/// <summary>The expected ways a Repository operation can fail.</summary>
public enum RepositoryError
{
    /// <summary>Not classified; treat as a failure.</summary>
    Unknown,

    /// <summary>The destination holds no repository marker.</summary>
    NotARepository,

    /// <summary><c>init</c> found an existing repository.</summary>
    AlreadyARepository,

    /// <summary><c>init</c> found unrelated files at the destination.</summary>
    DestinationNotEmpty,

    /// <summary>No key file opens with the given credential.</summary>
    WrongCredential,

    /// <summary>The repository uses a format version this build does not support.</summary>
    UnsupportedFormat,

    /// <summary>A repository file is malformed or fails authentication.</summary>
    Corrupt,

    /// <summary>No snapshot (or more than one) matches the given ID or prefix.</summary>
    SnapshotNotFound,

    /// <summary>A backup source does not exist, or two sources share a name.</summary>
    InvalidSource,

    /// <summary>A restore target exists and is not empty.</summary>
    TargetNotEmpty,

    /// <summary>A conflicting Lock is held: an exclusive one, or shared ones when an exclusive lock was requested.</summary>
    Locked,

    /// <summary>No lock (or more than one) matches the given ID or prefix.</summary>
    LockNotFound,

    /// <summary>A path inside a snapshot does not exist, or names a file where a folder is needed.</summary>
    PathNotFound,
}
