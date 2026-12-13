using ShadowBackup.FileSystem;
using ShadowBackup.Windows;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// The real Windows file system, except that reading the content of the files <paramref name="gated"/> picks waits
/// until the test calls <see cref="Release"/> (or the run is cancelled). It holds a backup in the middle of its run, so a
/// test can attach to it, cancel it or restart the service under it. Writing an alternate data stream of a gated file
/// waits the same way, which holds a restore (of a file that has one). Register it in place of the service's
/// <see cref="IFileSystemMetadata"/>. With <paramref name="holdsClassify"/>, inspecting what kind of entry a gated file is
/// waits too, which holds both the backup's scan and its counting pass before either gets past that file.
/// </summary>
internal sealed class GatedFileSystem(Func<string, bool> gated, bool holdsClassify = false) : IFileSystemMetadata
{
    private readonly WindowsFileSystemMetadata _inner = WindowsFileSystemMetadata.Instance;
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gates the file named <paramref name="fileName"/>, wherever it is.</summary>
    public static GatedFileSystem ForFileNamed(string fileName) =>
        new(path => string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase));

    /// <summary>Gates the file named <paramref name="fileName"/>: inspecting it waits, not only reading it.</summary>
    public static GatedFileSystem HoldingClassifyOf(string fileName) =>
        new(path => string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase), holdsClassify: true);

    /// <summary>Completes when a run first waits at the gate.</summary>
    public Task Reached => _reached.Task;

    /// <summary>Lets every waiting and later read through.</summary>
    public void Release() => _released.TrySetResult();

    /// <summary>Marks the gate reached and waits until it is released.</summary>
    internal async Task WaitAsync(CancellationToken cancellationToken)
    {
        _reached.TrySetResult();
        await _released.Task.WaitAsync(cancellationToken);
    }

    public Stream OpenRead(string path)
    {
        var stream = _inner.OpenRead(path);
        return gated(path) ? new GatedStream(stream, this) : stream;
    }

    public FileMetadata Read(string path) => _inner.Read(path);

    public EntryKind Classify(string path, FileAttributes attributes)
    {
        if (holdsClassify && gated(path))
        {
            WaitAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        return _inner.Classify(path, attributes);
    }

    public byte[]? ReadSecurityDescriptor(string path) => _inner.ReadSecurityDescriptor(path);

    public void WriteSecurityDescriptor(string path, byte[] descriptor) => _inner.WriteSecurityDescriptor(path, descriptor);

    public void CreateJunction(string path, string target) => _inner.CreateJunction(path, target);

    public IReadOnlyList<string> ListStreams(string path) => _inner.ListStreams(path);

    public IReadOnlyList<NamedStreamSize> ListStreamSizes(string path) => _inner.ListStreamSizes(path);

    public Stream OpenStream(string path, string name) => _inner.OpenStream(path, name);

    /// <summary>Writing an alternate data stream of a gated file waits at the gate: it holds a restore mid-way.</summary>
    public Stream CreateStream(string path, string name)
    {
        var stream = _inner.CreateStream(path, name);
        return gated(path) ? new GatedWriteStream(stream, this) : stream;
    }

    /// <summary>A file whose reads wait at the gate.</summary>
    private sealed class GatedStream(Stream inner, GatedFileSystem gate) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            gate._reached.TrySetResult();
            await gate._released.Task.WaitAsync(cancellationToken);
            return await inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
        {
            gate._reached.TrySetResult();
            gate._released.Task.Wait();
            return inner.Read(buffer, offset, count);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>A restored alternate data stream whose writes wait at the gate.</summary>
internal sealed class GatedWriteStream(Stream inner, GatedFileSystem gate) : Stream
{
    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => throw new NotSupportedException();
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        await inner.WriteAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
    {
        gate.WaitAsync(CancellationToken.None).GetAwaiter().GetResult();
        inner.Write(buffer, offset, count);
    }

    public override void Flush() => inner.Flush();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync();
        await base.DisposeAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
