namespace ShadowBackup;

/// <summary>
/// The stable codes of the warnings the engine records (<see cref="RunWarning.Code"/>), so a client can show each one in
/// its user's language, with <see cref="RunWarning.Args"/> filled in, and fall back to the English
/// <see cref="RunWarning.Message"/> for a code it does not know. A code never changes meaning; the service sends the same
/// codes (ServiceMessageCodes in ShadowBackup.Contracts lists every one).
/// </summary>
public static class WarningCodes
{
    /// <summary>A folder could not be listed. Args: the error.</summary>
    public const string CannotListFolder = "CannotListFolder";

    /// <summary>A file could not be read. Args: the error.</summary>
    public const string CannotReadFile = "CannotReadFile";

    /// <summary>A symlink or junction could not be read. Args: the error.</summary>
    public const string CannotReadLink = "CannotReadLink";

    /// <summary>An entry's security descriptor could not be read. Args: the error.</summary>
    public const string CannotReadDescriptor = "CannotReadDescriptor";

    /// <summary>A file's alternate data streams could not be read. Args: the error.</summary>
    public const string CannotReadStreams = "CannotReadStreams";

    /// <summary>A cloud placeholder not stored locally was skipped.</summary>
    public const string SkippedCloudFile = "SkippedCloudFile";

    /// <summary>An EFS-encrypted file was skipped.</summary>
    public const string SkippedEncryptedFile = "SkippedEncryptedFile";

    /// <summary>A reparse point that is neither a symlink nor a junction was skipped.</summary>
    public const string SkippedReparsePoint = "SkippedReparsePoint";

    /// <summary>An alternate data stream whose name cannot be stored was skipped. Args: the stream's name.</summary>
    public const string SkippedStreamName = "SkippedStreamName";

    /// <summary>The parent snapshot's tree for a folder is damaged, so its files were read again. Args: the error.</summary>
    public const string ParentTreeDamaged = "ParentTreeDamaged";

    /// <summary>A folder the run's account may not read was skipped. Args: the account.</summary>
    public const string FolderNotReadable = "FolderNotReadable";

    /// <summary>A file the run's account may not read was skipped. Args: the account.</summary>
    public const string FileNotReadable = "FileNotReadable";

    /// <summary>A folder was not restored because its tree is damaged. Args: the error.</summary>
    public const string FolderNotRestored = "FolderNotRestored";

    /// <summary>An entry of a type a newer version wrote was not restored. Args: the type.</summary>
    public const string UnknownTypeNotRestored = "UnknownTypeNotRestored";

    /// <summary>A link was not restored because an entry with its name is in the way.</summary>
    public const string LinkInTheWay = "LinkInTheWay";

    /// <summary>A junction could not be recreated. Args: its target, the error.</summary>
    public const string CannotRecreateJunction = "CannotRecreateJunction";

    /// <summary>A symlink could not be recreated. Args: its target, the error.</summary>
    public const string CannotRecreateSymlink = "CannotRecreateSymlink";

    /// <summary>Restored, but its timestamps or attributes could not be set. Args: the error.</summary>
    public const string TimestampsNotRestored = "TimestampsNotRestored";

    /// <summary>Restored without metadata a newer version wrote. Args: the metadata's names.</summary>
    public const string UnknownMetadataNotRestored = "UnknownMetadataNotRestored";

    /// <summary>Restored, but its security descriptor could not be applied. Args: the error.</summary>
    public const string SecurityNotRestored = "SecurityNotRestored";

    /// <summary>Restored, but an alternate data stream could not be written. Args: the stream's name, the error.</summary>
    public const string StreamNotRestored = "StreamNotRestored";

    /// <summary>A file was not restored because a file with its name is in the way.</summary>
    public const string FileInTheWay = "FileInTheWay";

    /// <summary>A folder was not restored because a folder with its name is in the way.</summary>
    public const string FolderInTheWay = "FolderInTheWay";

    /// <summary>An entry was not restored. Args: the error.</summary>
    public const string NotRestored = "NotRestored";

    /// <summary>A file was not restored because another program has the existing file open.</summary>
    public const string FileInUse = "FileInUse";

    /// <summary>The repository lock could not be released. Args: the error.</summary>
    public const string LockNotReleased = "LockNotReleased";

    /// <summary>A source was read live because it is not on a local volume.</summary>
    public const string ReadLiveNotLocal = "ReadLiveNotLocal";

    /// <summary>The sources were read live because no shadow copy could be made. Args: the error.</summary>
    public const string ReadLive = "ReadLive";
}
