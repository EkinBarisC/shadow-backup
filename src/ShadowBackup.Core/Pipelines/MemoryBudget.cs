namespace ShadowBackup.Pipelines;

/// <summary>
/// An asynchronous byte budget: producers reserve the size of a buffer before creating it and the stage that drops
/// the buffer releases it, so the data in flight between those points never exceeds <see cref="Capacity"/>.
/// Waiters are served in order. A request larger than the capacity is clamped to it, so it still runs, alone.
/// </summary>
internal sealed class MemoryBudget
{
    private readonly Lock _lock = new();
    private readonly Queue<(long Size, TaskCompletionSource Waiter)> _waiters = new();
    private long _available;

    public MemoryBudget(long capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Capacity = capacity;
        _available = capacity;
    }

    public long Capacity { get; }

    /// <summary>Waits until <paramref name="size"/> bytes (at most <see cref="Capacity"/>) are free and reserves them.</summary>
    /// <returns>The amount reserved; pass it to <see cref="Release"/>.</returns>
    /// <remarks>A cancelled wait may still be granted later; only cancel when the whole pipeline is being abandoned.</remarks>
    public async ValueTask<long> AcquireAsync(long size, CancellationToken cancellationToken)
    {
        size = Math.Clamp(size, 0, Capacity);
        TaskCompletionSource waiter;
        lock (_lock)
        {
            if (_waiters.Count == 0 && _available >= size)
            {
                _available -= size;
                return size;
            }

            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Enqueue((size, waiter));
        }

        await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return size;
    }

    public void Release(long size)
    {
        List<TaskCompletionSource>? ready = null;
        lock (_lock)
        {
            _available += size;
            while (_waiters.TryPeek(out var next) && _available >= next.Size)
            {
                _waiters.Dequeue();
                _available -= next.Size;
                (ready ??= []).Add(next.Waiter);
            }
        }

        ready?.ForEach(waiter => waiter.TrySetResult());
    }
}
