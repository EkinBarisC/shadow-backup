using System.Collections.Concurrent;

using ShadowBackup.FileSystem;
using ShadowBackup.Windows;

namespace ShadowBackup.Tests;

/// <summary>
/// Real NTFS metadata, with security descriptors made up by the test: by file name, else a default for files and one
/// for folders. Descriptors applied on restore are recorded instead of written; a name can be made to fail either way.
/// </summary>
internal sealed class DescriptorFileSystem(byte[] fileDescriptor, byte[] folderDescriptor) : IFileSystemMetadata
{
    public ConcurrentDictionary<string, byte[]> Descriptors { get; } = new(StringComparer.Ordinal);

    /// <summary>The descriptors restore applied, by full path.</summary>
    public ConcurrentDictionary<string, byte[]> Written { get; } = new(StringComparer.Ordinal);

    public string? RefuseRead { get; init; }

    public string? RefuseWrite { get; init; }

    public FileMetadata Read(string path) => WindowsFileSystemMetadata.Instance.Read(path);

    public EntryKind Classify(string path, FileAttributes attributes) => WindowsFileSystemMetadata.Instance.Classify(path, attributes);

    public Stream OpenRead(string path) => WindowsFileSystemMetadata.Instance.OpenRead(path);

    public byte[]? ReadSecurityDescriptor(string path) =>
        Path.GetFileName(path) == RefuseRead ? throw new UnauthorizedAccessException("Access is denied.")
        : Descriptors.TryGetValue(Path.GetFileName(path), out var descriptor) ? descriptor
        : Directory.Exists(path) ? folderDescriptor
        : fileDescriptor;

    public void WriteSecurityDescriptor(string path, byte[] descriptor)
    {
        if (Path.GetFileName(path) == RefuseWrite)
        {
            throw new UnauthorizedAccessException("This security ID may not be assigned as the owner of this object.");
        }

        Written[path] = descriptor;
    }

    public IReadOnlyList<string> ListStreams(string path) => WindowsFileSystemMetadata.Instance.ListStreams(path);

    public IReadOnlyList<NamedStreamSize> ListStreamSizes(string path) => WindowsFileSystemMetadata.Instance.ListStreamSizes(path);

    public Stream OpenStream(string path, string name) => WindowsFileSystemMetadata.Instance.OpenStream(path, name);

    public Stream CreateStream(string path, string name) => WindowsFileSystemMetadata.Instance.CreateStream(path, name);

    public void CreateJunction(string path, string target) => WindowsFileSystemMetadata.Instance.CreateJunction(path, target);
}
