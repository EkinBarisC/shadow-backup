using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace ShadowBackup.Storage;

/// <summary>A thread-safe, process-local <see cref="IStorageBackend"/> for tests and tooling.</summary>
public sealed class InMemoryStorageBackend : IStorageBackend
{
    private readonly ConcurrentDictionary<string, byte[]> _objects = new(StringComparer.Ordinal);

    public Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        StorageName.Validate(name);
        cancellationToken.ThrowIfCancellationRequested();

        var copy = content.ToArray();
        if (_objects.TryAdd(name, copy))
        {
            return Task.FromResult(true);
        }

        return _objects[name].AsSpan().SequenceEqual(copy)
            ? Task.FromResult(false)
            : throw new StorageConflictException(name);
    }

    public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        StorageName.Validate(name);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Find(name).ToArray());
    }

    public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default)
    {
        StorageName.Validate(name);
        cancellationToken.ThrowIfCancellationRequested();
        var content = Find(name);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset + length, content.LongLength, nameof(length));
        return Task.FromResult(content.AsSpan((int)offset, length).ToArray());
    }

    public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        var names = _objects.Keys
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

    public Task DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        StorageName.Validate(name);
        cancellationToken.ThrowIfCancellationRequested();
        _objects.TryRemove(name, out _);
        return Task.CompletedTask;
    }

    private byte[] Find(string name) =>
        _objects.TryGetValue(name, out var content) ? content : throw new StorageObjectNotFoundException(name);
}
