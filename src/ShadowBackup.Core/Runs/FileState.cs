using System.Globalization;

using ShadowBackup.FileSystem;

namespace ShadowBackup.Runs;

/// <summary>
/// A file's metadata as seen before its content is read: what change detection compares and what the tree node stores.
/// <see cref="Ctime"/> and <see cref="FileId"/> are only available where the <see cref="IFileSystemMetadata"/> provides them.
/// </summary>
internal sealed record FileState(long Size, DateTimeOffset Btime, DateTimeOffset Mtime, DateTimeOffset? Ctime, FileAttributes Attributes, string? FileId)
{
    /// <summary>Reads the metadata without opening the file for reading, so files locked by other programs still answer.</summary>
    /// <exception cref="IOException">The file is gone or its metadata cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file's metadata is denied.</exception>
    public static FileState Read(IFileSystemMetadata fileSystem, string path)
    {
        var metadata = fileSystem.Read(path);
        return new FileState(
            metadata.Size,
            metadata.Created,
            metadata.Modified,
            metadata.Changed,
            metadata.Attributes,
            metadata.FileId is { } id ? "0x" + id.ToString("x16", CultureInfo.InvariantCulture) : null);
    }
}
