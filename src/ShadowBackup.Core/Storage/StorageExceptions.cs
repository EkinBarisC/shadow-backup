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
