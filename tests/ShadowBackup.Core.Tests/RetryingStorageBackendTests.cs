using System.Runtime.CompilerServices;

using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>Bounded retries with backoff for transient storage errors (SMB backend, spec #26).</summary>
public sealed class RetryingStorageBackendTests
{
    private static readonly RetryPolicy Policy = new(MaxAttempts: 4, InitialDelay: TimeSpan.FromSeconds(1), MaxDelay: TimeSpan.FromSeconds(3));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_transient_failure_is_retried_after_a_backoff_and_the_operation_succeeds()
    {
        var faulty = new FaultInjectingBackend(new InMemoryStorageBackend());
        var time = new RecordingTimeProvider();
        var backend = new RetryingStorageBackend(faulty, IsIOException, Policy, time);
        faulty.Arm(new Fault(0, FaultKind.Fail));

        await backend.PutIfAbsentAsync("data/ab/abc", "one"u8.ToArray(), Ct);

        Assert.Equal("one"u8.ToArray(), await faulty.Inner.GetAsync("data/ab/abc", Ct));
        Assert.Equal(2, faulty.Trace.Count);
        Assert.Equal([TimeSpan.FromSeconds(1)], time.Delays);
    }

    [Fact]
    public async Task A_write_that_took_effect_before_its_error_is_retried_as_an_identical_put()
    {
        var faulty = new FaultInjectingBackend(new InMemoryStorageBackend());
        var backend = new RetryingStorageBackend(faulty, IsIOException, Policy, new RecordingTimeProvider());
        faulty.Arm(new Fault(0, FaultKind.FailAfterWrite));

        await backend.PutIfAbsentAsync("index/x", "one"u8.ToArray(), Ct);
        faulty.Arm(new Fault(0, FaultKind.FailAfterWrite));
        await backend.DeleteAsync("index/x", Ct);

        Assert.Empty(await PruneTests.NamesAsync(faulty.Inner));
    }

    [Fact]
    public async Task Retries_are_bounded_with_growing_capped_delays_and_the_last_error_surfaces()
    {
        var faulty = new FaultInjectingBackend(new InMemoryStorageBackend());
        var time = new RecordingTimeProvider();
        var backend = new RetryingStorageBackend(faulty, IsIOException, Policy, time);
        faulty.Arm(new Fault(0, FaultKind.PowerLoss));

        await Assert.ThrowsAsync<IOException>(() => backend.GetAsync("config", Ct));

        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)], time.Delays);
    }

    [Fact]
    public async Task Errors_that_are_not_transient_are_not_retried()
    {
        var faulty = new FaultInjectingBackend(new InMemoryStorageBackend());
        var time = new RecordingTimeProvider();
        var backend = new RetryingStorageBackend(faulty, IsIOException, Policy, time);
        await backend.PutIfAbsentAsync("data/ab/abc", "one"u8.ToArray(), Ct);
        faulty.Arm(null);

        await Assert.ThrowsAsync<StorageObjectNotFoundException>(() => backend.GetAsync("snapshots/missing", Ct));
        await Assert.ThrowsAsync<StorageConflictException>(() => backend.PutIfAbsentAsync("data/ab/abc", "two"u8.ToArray(), Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => backend.GetRangeAsync("data/ab/abc", 2, 5, Ct));

        Assert.Equal(3, faulty.Trace.Count);
        Assert.Empty(time.Delays);
    }

    [Fact]
    public async Task A_cancelled_operation_is_not_retried()
    {
        var faulty = new FaultInjectingBackend(new InMemoryStorageBackend());
        var time = new RecordingTimeProvider();
        var backend = new RetryingStorageBackend(faulty, _ => true, Policy, time);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.GetAsync("config", cancelled.Token));

        Assert.Single(faulty.Trace);
        Assert.Empty(time.Delays);
    }

    [Fact]
    public async Task A_listing_interrupted_by_a_transient_failure_resumes_without_repeating_or_losing_names()
    {
        var inner = new InMemoryStorageBackend();
        foreach (var name in new[] { "data/00/a", "data/11/b", "data/22/c", "data/33/d" })
        {
            await inner.PutIfAbsentAsync(name, new byte[] { 1 }, Ct);
        }

        var flaky = new ListFailsOnceAfter(inner, yielded: 2);
        var backend = new RetryingStorageBackend(flaky, IsIOException, Policy, new RecordingTimeProvider());

        var names = await backend.ListAsync("data/", Ct).ToListAsync(Ct);

        Assert.Equal(["data/00/a", "data/11/b", "data/22/c", "data/33/d"], names);
        Assert.Equal(2, flaky.Listings);
    }

    [Fact]
    public void The_default_policy_retries_a_few_times_within_a_minute()
    {
        var policy = RetryPolicy.Default;

        Assert.InRange(policy.MaxAttempts, 3, 10);
        var total = Enumerable.Range(1, policy.MaxAttempts - 1).Select(policy.DelayBeforeRetry).Aggregate(TimeSpan.Zero, (sum, delay) => sum + delay);
        Assert.InRange(total, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(1));
    }

    private static bool IsIOException(Exception exception) => exception is IOException;

    /// <summary>Lists its inner backend, but the first listing fails with an <see cref="IOException"/> after some names.</summary>
    private sealed class ListFailsOnceAfter(IStorageBackend inner, int yielded) : IStorageBackend
    {
        public int Listings { get; private set; }

        public Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
            inner.PutIfAbsentAsync(name, content, cancellationToken);

        public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default) => inner.GetAsync(name, cancellationToken);

        public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default) =>
            inner.GetRangeAsync(name, offset, length, cancellationToken);

        public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var first = Listings++ == 0;
            var count = 0;
            await foreach (var name in inner.ListAsync(prefix, cancellationToken))
            {
                if (first && count++ == yielded)
                {
                    throw new IOException("The specified network name is no longer available.");
                }

                yield return name;
            }
        }

        public Task DeleteAsync(string name, CancellationToken cancellationToken = default) => inner.DeleteAsync(name, cancellationToken);
    }

    /// <summary>A <see cref="TimeProvider"/> whose timers fire at once and that records every requested delay.</summary>
    private sealed class RecordingTimeProvider : TimeProvider
    {
        private readonly List<TimeSpan> _delays = [];

        public IReadOnlyList<TimeSpan> Delays
        {
            get
            {
                lock (_delays)
                {
                    return [.. _delays];
                }
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_delays)
            {
                _delays.Add(dueTime);
            }

            return System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }
}
