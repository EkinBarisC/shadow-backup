namespace ShadowBackup.FileSystem;

/// <summary>
/// What .NET offers on every platform: no change time or file ID (so change detection reads every file), symlinks only,
/// and no junctions.
/// </summary>
public sealed class PortableFileSystemMetadata : IFileSystemMetadata
{
    public static PortableFileSystemMetadata Instance { get; } = new();

    private PortableFileSystemMetadata()
    {
    }

    public FileMetadata Read(string path)
    {
        var file = new FileInfo(path);
        if ((int)file.Attributes == -1)
        {
            // FileSystemInfo reports a missing entry as all attributes set.
            throw new FileNotFoundException($"'{path}' does not exist.", path);
        }

        return new FileMetadata(
            file.Attributes.HasFlag(FileAttributes.Directory) ? 0 : file.Length,
            Utc(file.CreationTimeUtc),
            Utc(file.LastWriteTimeUtc),
            Changed: null,
            file.Attributes,
            FileId: null);
    }

    public LinkKind GetLinkKind(string path)
    {
        var info = new FileInfo(path);
        return info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is not null ? LinkKind.Symlink : LinkKind.None;
    }

    public void CreateJunction(string path, string target) =>
        throw new IOException("Junctions cannot be created on this platform.");

    private static DateTimeOffset Utc(DateTime utc) => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
}
