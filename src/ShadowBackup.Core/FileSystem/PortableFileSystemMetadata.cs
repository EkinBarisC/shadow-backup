namespace ShadowBackup.FileSystem;

/// <summary>
/// What .NET offers on every platform: no change time or file ID (so change detection reads every file), symlinks only,
/// no junctions, no cloud placeholders, no security descriptors and no alternate data streams.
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

    public EntryKind Classify(string path, FileAttributes attributes)
    {
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return new FileInfo(path).LinkTarget is not null ? EntryKind.Symlink : EntryKind.OtherReparsePoint;
        }

        return attributes.HasFlag(FileAttributes.Encrypted) && !attributes.HasFlag(FileAttributes.Directory) ? EntryKind.Encrypted : EntryKind.Regular;
    }

    /// <summary>A plain shared read; the platform decides whether the access time moves.</summary>
    public Stream OpenRead(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0, FileOptions.SequentialScan | FileOptions.Asynchronous);

    public byte[]? ReadSecurityDescriptor(string path) => null;

    public void WriteSecurityDescriptor(string path, byte[] descriptor) =>
        throw new IOException("Security descriptors cannot be applied on this platform.");

    public IReadOnlyList<string> ListStreams(string path) => [];

    public Stream OpenStream(string path, string name) =>
        throw new FileNotFoundException("Alternate data streams do not exist on this platform.", path);

    public Stream CreateStream(string path, string name) =>
        throw new IOException("Alternate data streams cannot be written on this platform.");

    public void CreateJunction(string path, string target) =>
        throw new IOException("Junctions cannot be created on this platform.");

    private static DateTimeOffset Utc(DateTime utc) => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
}
