using System.Collections.Concurrent;

using ShadowBackup.FileSystem;
using ShadowBackup.Windows;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// The real Windows file system, recording for every file content read whether the reading thread ran in Windows
/// background mode at the time (as Windows reports it). Register it in place of the service's <see cref="IFileSystemMetadata"/>.
/// </summary>
internal sealed class PriorityProbeFileSystem : IFileSystemMetadata
{
    private readonly WindowsFileSystemMetadata _inner = WindowsFileSystemMetadata.Instance;
    private readonly ConcurrentQueue<bool> _reads = new();

    /// <summary>The reads recorded since the last call: <see langword="true"/> for each one made in background mode.</summary>
    public IReadOnlyList<bool> TakeReads()
    {
        var reads = new List<bool>();
        while (_reads.TryDequeue(out var read))
        {
            reads.Add(read);
        }

        return reads;
    }

    public Stream OpenRead(string path)
    {
        _reads.Enqueue(BackgroundMode.IsCurrentThreadInBackground);
        return _inner.OpenRead(path);
    }

    public FileMetadata Read(string path) => _inner.Read(path);

    public EntryKind Classify(string path, FileAttributes attributes) => _inner.Classify(path, attributes);

    public byte[]? ReadSecurityDescriptor(string path) => _inner.ReadSecurityDescriptor(path);

    public void WriteSecurityDescriptor(string path, byte[] descriptor) => _inner.WriteSecurityDescriptor(path, descriptor);

    public void CreateJunction(string path, string target) => _inner.CreateJunction(path, target);

    public IReadOnlyList<string> ListStreams(string path) => _inner.ListStreams(path);

    public IReadOnlyList<NamedStreamSize> ListStreamSizes(string path) => _inner.ListStreamSizes(path);

    public Stream OpenStream(string path, string name) => _inner.OpenStream(path, name);

    public Stream CreateStream(string path, string name) => _inner.CreateStream(path, name);
}
