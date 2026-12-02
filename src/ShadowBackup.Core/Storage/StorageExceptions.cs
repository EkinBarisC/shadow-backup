namespace ShadowBackup.Storage;

/// <summary>A storage backend failure that the engine treats as an expected, typed condition.</summary>
public class StorageException : Exception
{
    public StorageException()
    {
    }

    public StorageException(string message)
        : base(message)
    {
    }

    public StorageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The requested object does not exist.</summary>
public sealed class StorageObjectNotFoundException : StorageException
{
    public StorageObjectNotFoundException()
    {
    }

    public StorageObjectNotFoundException(string name)
        : base($"Object '{name}' does not exist.")
    {
    }

    public StorageObjectNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A put-if-absent found an existing object with the same name but different content (docs/format.md §2).</summary>
public sealed class StorageConflictException : StorageException
{
    public StorageConflictException()
    {
    }

    public StorageConflictException(string name)
        : base($"Object '{name}' already exists with different content.")
    {
    }

    public StorageConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The Destination itself cannot be used: it is unreachable or refuses the credentials. Unlike other storage errors this
/// says nothing about the repository; the user fixes it outside Shadow Backup (the network, the NAS, the credential).
/// </summary>
public abstract class StorageConnectionException : StorageException
{
    protected StorageConnectionException()
    {
    }

    protected StorageConnectionException(string message)
        : base(message)
    {
    }

    protected StorageConnectionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The Destination cannot be reached, or the connection to it was lost and retries did not bring it back.</summary>
public sealed class StorageUnreachableException : StorageConnectionException
{
    public StorageUnreachableException()
    {
    }

    public StorageUnreachableException(string message)
        : base(message)
    {
    }

    public StorageUnreachableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The Destination refused the credentials (or the current account, when none are configured).</summary>
public sealed class StorageCredentialsRejectedException : StorageConnectionException
{
    public StorageCredentialsRejectedException()
    {
    }

    public StorageCredentialsRejectedException(string message)
        : base(message)
    {
    }

    public StorageCredentialsRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
