using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.Service.State;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// Repositories the service opens, except that once the test calls <see cref="Hold"/>, deleting a file waits until it
/// calls <see cref="Release"/> (or the run is cancelled). A prune deletes only after it has reported its reindex step, so
/// this holds a prune there, long enough for a client to see that step. Register it with <see cref="Hook"/>.
/// </summary>
internal sealed class HeldDeletes : IStorageInterceptor
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _holding;

    /// <summary>Completes when a run first waits to delete.</summary>
    public Task Reached => _reached.Task;

    /// <summary>A <c>configureServices</c> hook: <see cref="ServiceTestHost.ReadLive"/>, with repositories opened through this hold.</summary>
    public Action<IServiceCollection> Hook => services =>
    {
        ServiceTestHost.ReadLive(services);
        services.RemoveAll<IStorageInterceptor>();
        services.AddSingleton<IStorageInterceptor>(this);
    };

    /// <summary>From now on, deletes wait (until <see cref="Release"/>); before, they go through, as a forget's do.</summary>
    public void Hold() => _holding = true;

    /// <summary>Lets every waiting and later delete through.</summary>
    public void Release() => _released.TrySetResult();

    public IStorageBackend Wrap(IStorageBackend backend) => new Held(backend, this);

    private sealed class Held(IStorageBackend inner, HeldDeletes hold) : IStorageBackend
    {
        public Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
            inner.PutIfAbsentAsync(name, content, cancellationToken);

        public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default) =>
            inner.GetAsync(name, cancellationToken);

        public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default) =>
            inner.GetRangeAsync(name, offset, length, cancellationToken);

        public IAsyncEnumerable<string> ListAsync(string prefix, CancellationToken cancellationToken = default) =>
            inner.ListAsync(prefix, cancellationToken);

        public async Task DeleteAsync(string name, CancellationToken cancellationToken = default)
        {
            if (hold._holding)
            {
                hold._reached.TrySetResult();
                await hold._released.Task.WaitAsync(cancellationToken);
            }

            await inner.DeleteAsync(name, cancellationToken);
        }
    }
}
