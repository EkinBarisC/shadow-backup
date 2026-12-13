using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.Service.State;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// Repositories the service opens, except that reading a whole pack after the first <paramref name="packsThrough"/>
/// waits until the test calls <see cref="Release"/> (or the run is cancelled). Only a verify reads whole packs, so it
/// holds a verify part-way, after its progress for the packs let through. Register it with <see cref="Hook"/>.
/// </summary>
internal sealed class GatedStorage(int packsThrough) : IStorageInterceptor
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _packsRead;

    /// <summary>Completes when a run first waits at the gate.</summary>
    public Task Reached => _reached.Task;

    /// <summary>A <c>configureServices</c> hook: <see cref="ServiceTestHost.ReadLive"/>, with repositories opened through this gate.</summary>
    public Action<IServiceCollection> Hook => services =>
    {
        ServiceTestHost.ReadLive(services);
        services.RemoveAll<IStorageInterceptor>();
        services.AddSingleton<IStorageInterceptor>(this);
    };

    /// <summary>Lets every waiting and later read through.</summary>
    public void Release() => _released.TrySetResult();

    public IStorageBackend Wrap(IStorageBackend backend) => new Gated(backend, this);

    private async Task PassAsync(string name, CancellationToken cancellationToken)
    {
        if (name.StartsWith("data/", StringComparison.Ordinal) && Interlocked.Increment(ref _packsRead) > packsThrough)
        {
            _reached.TrySetResult();
            await _released.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class Gated(IStorageBackend inner, GatedStorage gate) : IStorageBackend
    {
        public Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
            inner.PutIfAbsentAsync(name, content, cancellationToken);

        public async Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
        {
            await gate.PassAsync(name, cancellationToken);
            return await inner.GetAsync(name, cancellationToken);
        }

        public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default) =>
            inner.GetRangeAsync(name, offset, length, cancellationToken);

        public IAsyncEnumerable<string> ListAsync(string prefix, CancellationToken cancellationToken = default) =>
            inner.ListAsync(prefix, cancellationToken);

        public Task DeleteAsync(string name, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(name, cancellationToken);
    }
}
