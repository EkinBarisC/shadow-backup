namespace ShadowBackup.FileSystem;

/// <summary>
/// The platform-specific part of reading and writing source files: metadata that .NET does not expose portably (change
/// time, file ID, the kind of a reparse point) and creating junctions. Core ships <see cref="PortableFileSystemMetadata"/>;
/// the Windows implementation lives in ShadowBackup.Windows (ADR 0009). Set it on <see cref="Repository.FileSystem"/>.
/// </summary>
/// <remarks>Implementations never follow links: they read the link itself.</remarks>
public interface IFileSystemMetadata
{
    /// <summary>Reads a file's (or link's) metadata without opening it for reading, so files locked by other programs still answer.</summary>
    /// <exception cref="IOException">The entry is gone or its metadata cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the entry's metadata is denied.</exception>
    FileMetadata Read(string path);

    /// <summary>Whether the reparse point at <paramref name="path"/> is a symlink, a junction, or neither.</summary>
    /// <exception cref="IOException">The entry is gone or cannot be inspected.</exception>
    /// <exception cref="UnauthorizedAccessException">Access is denied.</exception>
    LinkKind GetLinkKind(string path);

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

/// <summary>The kinds of reparse point a backup stores as links (ADR 0014). Any other reparse point is not a link.</summary>
public enum LinkKind
{
    None,
    Symlink,
    Junction,
}
