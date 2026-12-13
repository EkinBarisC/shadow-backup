using ShadowBackup.FileSystem;
using ShadowBackup.Windows;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// The real Windows file system (or <paramref name="inner"/>, e.g. a <see cref="GatedFileSystem"/> to hold the run),
/// except that listing stream sizes fails with an unexpected error. Only a backup's counting pass lists sizes for new
/// files, so it breaks the count while the scan reads everything as usual. Register it in place of the service's
/// <see cref="IFileSystemMetadata"/>.
/// </summary>
internal sealed class CountBreakingFileSystem(IFileSystemMetadata? inner = null) : IFileSystemMetadata
{
    private readonly IFileSystemMetadata _inner = inner ?? WindowsFileSystemMetadata.Instance;

    public IReadOnlyList<NamedStreamSize> ListStreamSizes(string path) => throw new InvalidOperationException("The count broke.");

    public FileMetadata Read(string path) => _inner.Read(path);

    public EntryKind Classify(string path, FileAttributes attributes) => _inner.Classify(path, attributes);

    public Stream OpenRead(string path) => _inner.OpenRead(path);

    public byte[]? ReadSecurityDescriptor(string path) => _inner.ReadSecurityDescriptor(path);

    public void WriteSecurityDescriptor(string path, byte[] descriptor) => _inner.WriteSecurityDescriptor(path, descriptor);

    public IReadOnlyList<string> ListStreams(string path) => _inner.ListStreams(path);

    public Stream OpenStream(string path, string name) => _inner.OpenStream(path, name);

    public Stream CreateStream(string path, string name) => _inner.CreateStream(path, name);

    public void CreateJunction(string path, string target) => _inner.CreateJunction(path, target);
}
