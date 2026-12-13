namespace ShadowBackup.FileSystem;

/// <summary>
/// The single place for platform file-system behaviour during backup and restore: metadata that .NET does not expose
/// portably (change time, file ID), what kind of entry a path is (link, cloud placeholder, EFS...), security
/// descriptors, alternate data streams, and creating junctions. Core ships <see cref="PortableFileSystemMetadata"/>, which answers "none" where
/// the platform has nothing; the Windows implementation lives in ShadowBackup.Windows (ADR 0009, ADR 0014). Set it on
/// <see cref="Repository.FileSystem"/>.
/// </summary>
/// <remarks>Implementations never follow links: they read and write the link itself.</remarks>
public interface IFileSystemMetadata
{
    /// <summary>Reads a file's (or link's) metadata without opening it for reading, so files locked by other programs still answer.</summary>
    /// <exception cref="IOException">The entry is gone or its metadata cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the entry's metadata is denied.</exception>
    FileMetadata Read(string path);

    /// <summary>
    /// What kind of entry <paramref name="path"/> is, given the <paramref name="attributes"/> its folder listing reported.
    /// Implementations may answer from the attributes alone when they show nothing special (no reparse point, not encrypted).
    /// </summary>
    /// <exception cref="IOException">The entry is gone or cannot be inspected.</exception>
    /// <exception cref="UnauthorizedAccessException">Access is denied.</exception>
    EntryKind Classify(string path, FileAttributes attributes);

    /// <summary>
    /// Opens a file's content for a backup read that leaves no trace: its access time, attributes and (for a hydrated
    /// cloud placeholder) hydration state stay as they were. Shares read, write and delete with other programs.
    /// </summary>
    /// <exception cref="IOException">The file is gone or cannot be opened.</exception>
    /// <exception cref="UnauthorizedAccessException">Access is denied.</exception>
    Stream OpenRead(string path);

    /// <summary>
    /// Reads the entry's security descriptor in self-relative binary form, with owner, group and DACL (never the SACL);
    /// <see langword="null"/> where the platform has none. Equal security gives equal bytes, so descriptors deduplicate.
    /// </summary>
    /// <exception cref="IOException">The entry is gone or its descriptor cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the descriptor is denied.</exception>
    byte[]? ReadSecurityDescriptor(string path);

    /// <summary>
    /// Applies a descriptor read by <see cref="ReadSecurityDescriptor"/> to the entry: owner, group and DACL exactly as
    /// stored (the restore privilege is used where available, so owners other than the caller can be set).
    /// </summary>
    /// <exception cref="IOException">The descriptor cannot be applied (also on platforms without descriptors).</exception>
    /// <exception cref="UnauthorizedAccessException">The caller may not set this owner, group or DACL.</exception>
    void WriteSecurityDescriptor(string path, byte[] descriptor);

    /// <summary>
    /// The names of the entry's named <c>$DATA</c> streams (alternate data streams such as <c>Zone.Identifier</c>), without
    /// the leading colon or the <c>:$DATA</c> type; empty where it has none or the platform has no streams.
    /// </summary>
    /// <exception cref="IOException">The entry is gone or its streams cannot be listed.</exception>
    /// <exception cref="UnauthorizedAccessException">Access is denied.</exception>
    IReadOnlyList<string> ListStreams(string path);

    /// <summary>
    /// The entry's named <c>$DATA</c> streams as <see cref="ListStreams"/> names them, each with its size, without reading
    /// their data. The default opens each stream for its length; implementations that list sizes with the names override it.
    /// </summary>
    /// <exception cref="IOException">The entry is gone or its streams cannot be listed.</exception>
    /// <exception cref="UnauthorizedAccessException">Access is denied.</exception>
    IReadOnlyList<NamedStreamSize> ListStreamSizes(string path)
    {
        var sizes = new List<NamedStreamSize>();
        foreach (var name in ListStreams(path))
        {
            using var stream = OpenStream(path, name);
            sizes.Add(new NamedStreamSize(name, stream.Length));
        }

        return sizes;
    }

    /// <summary>Opens the named stream <paramref name="name"/> of the entry for reading, sharing it with other readers and writers.</summary>
    /// <exception cref="IOException">The stream is gone or cannot be opened.</exception>
    /// <exception cref="UnauthorizedAccessException">Access is denied.</exception>
    Stream OpenStream(string path, string name);

    /// <summary>Creates (or replaces) the named stream <paramref name="name"/> of the existing entry and opens it for writing.</summary>
    /// <exception cref="IOException">The stream cannot be created (also on platforms without streams).</exception>
    /// <exception cref="UnauthorizedAccessException">Access is denied.</exception>
    Stream CreateStream(string path, string name);

    /// <summary>Creates a junction at <paramref name="path"/> (which must not exist) pointing at the absolute folder <paramref name="target"/>.</summary>
    /// <exception cref="IOException">The junction cannot be created (also on platforms without junctions).</exception>
    /// <exception cref="UnauthorizedAccessException">Access is denied.</exception>
    void CreateJunction(string path, string target);
}

/// <summary>A file's metadata as seen before its content is read.</summary>
/// <param name="Size">Content length in bytes.</param>
/// <param name="Created">Creation time.</param>
/// <param name="Modified">Last write time.</param>
/// <param name="Changed">Last metadata change time; <see langword="null"/> where the platform does not expose it.</param>
/// <param name="Attributes">File attributes.</param>
/// <param name="FileId">The file system's ID for the file; <see langword="null"/> where the platform does not expose it.</param>
public sealed record FileMetadata(long Size, DateTimeOffset Created, DateTimeOffset Modified, DateTimeOffset? Changed, FileAttributes Attributes, ulong? FileId);

/// <summary>A named <c>$DATA</c> stream of an entry and its size.</summary>
/// <param name="Name">The stream name, as <see cref="IFileSystemMetadata.ListStreams"/> gives it.</param>
/// <param name="Size">Its length in bytes.</param>
public sealed record NamedStreamSize(string Name, long Size);

/// <summary>What kind of entry a path is, which decides how a backup treats it (ADR 0014).</summary>
public enum EntryKind
{
    /// <summary>An ordinary file or folder.</summary>
    Regular,

    /// <summary>A symbolic link: stored as a link, never followed.</summary>
    Symlink,

    /// <summary>A junction (mount point reparse tag): stored as a link, never followed.</summary>
    Junction,

    /// <summary>A cloud placeholder (OneDrive, Dropbox...) whose content is not stored locally; reading it would download it.</summary>
    CloudPlaceholder,

    /// <summary>A cloud placeholder whose content is fully available locally.</summary>
    HydratedCloudPlaceholder,

    /// <summary>An EFS-encrypted file.</summary>
    Encrypted,

    /// <summary>Any other reparse point: never followed, skipped with a warning.</summary>
    OtherReparsePoint,
}
