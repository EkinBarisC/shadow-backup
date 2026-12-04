using System.Runtime.CompilerServices;

namespace ShadowBackup.Storage;

/// <summary>
/// An <see cref="IStorageBackend"/> over a local folder. Each write goes to a temporary file in the target folder,
/// is flushed to disk, and is then renamed into place, so an object is either fully present or absent.
/// </summary>
public sealed class LocalFileSystemBackend : IStorageBackend
{
    private const string TempSuffix = ".sb-tmp";

    private readonly string _root;

    public LocalFileSystemBackend(string rootPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootPath);
        _root = Path.GetFullPath(rootPath);
    }

    /// <summary>The absolute path of the repository folder.</summary>
    public string RootPath => _root;

    public async Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        var path = PathOf(name);
        if (File.Exists(path))
        {
            return await EnsureSameContentAsync(name, path, content, cancellationToken).ConfigureAwait(false);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tempPath = $"{path}.{Guid.NewGuid():N}{TempSuffix}";
        try
        {
            var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.Asynchronous);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(tempPath, path, overwrite: false);
                return true;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another writer won the race; it is only an error if its content differs.
                return await EnsureSameContentAsync(name, path, content, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    public async Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        var path = PathOf(name);
        try
        {
            return await ReadAllAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new StorageObjectNotFoundException($"Object '{name}' does not exist.", ex);
        }
    }

    public async Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        var path = PathOf(name);
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0, FileOptions.Asynchronous);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new StorageObjectNotFoundException($"Object '{name}' does not exist.", ex);
        }

        await using (stream.ConfigureAwait(false))
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(offset + length, stream.Length, nameof(length));
            var buffer = new byte[length];
            stream.Position = offset;
            await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
            return buffer;
        }
    }

    public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        if (!Directory.Exists(_root))
        {
            yield break;
        }

        var names = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith(TempSuffix, StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();

        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return name;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes the object, also while others read it. The file is first renamed to a temporary name (which listings
    /// skip), so the object is gone at once: Windows keeps a file that is still open under its name until the last
    /// reader closes it, and refuses to open it meanwhile.
    /// </summary>
    public Task DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathOf(name);
        var doomed = $"{path}.{Guid.NewGuid():N}{TempSuffix}";
        try
        {
            File.Move(path, doomed);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Task.CompletedTask;
        }

        File.Delete(doomed);
        return Task.CompletedTask;
    }

    private string PathOf(string name)
    {
        StorageName.Validate(name);
        return Path.Join(_root, name.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>
    /// Reads the whole file, letting others read it and delete it meanwhile: a prune deletes objects the service may be
    /// reading at the same time, and must not fail because of it (<see cref="File.ReadAllBytesAsync(string, CancellationToken)"/>
    /// does not share delete).
    /// </summary>
    private static async Task<byte[]> ReadAllAsync(string path, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            var content = new byte[stream.Length];
            await stream.ReadExactlyAsync(content, cancellationToken).ConfigureAwait(false);
            return content;
        }
    }

    private static async Task<bool> EnsureSameContentAsync(string name, string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        var existing = await ReadAllAsync(path, cancellationToken).ConfigureAwait(false);
        return existing.AsSpan().SequenceEqual(content.Span) ? false : throw new StorageConflictException(name);
    }
}
