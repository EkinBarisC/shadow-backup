using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>Wraps a backend, records the order of successful writes, and can fail a chosen write.</summary>
internal sealed class RecordingBackend(IStorageBackend inner) : IStorageBackend
{
    public List<string> Puts { get; } = [];

    /// <summary>Writes whose name matches make the put throw an <see cref="IOException"/> instead of storing anything.</summary>
    public Func<string, bool> FailPut { get; set; } = _ => false;

    public async Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        if (FailPut(name))
        {
            throw new IOException($"Simulated write failure for '{name}'.");
        }

        var written = await inner.PutIfAbsentAsync(name, content, cancellationToken);
        Puts.Add(name);
        return written;
    }

    public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default) => inner.GetAsync(name, cancellationToken);

    public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default) =>
        inner.GetRangeAsync(name, offset, length, cancellationToken);

    public IAsyncEnumerable<string> ListAsync(string prefix, CancellationToken cancellationToken = default) => inner.ListAsync(prefix, cancellationToken);

    public Task DeleteAsync(string name, CancellationToken cancellationToken = default) => inner.DeleteAsync(name, cancellationToken);
}
