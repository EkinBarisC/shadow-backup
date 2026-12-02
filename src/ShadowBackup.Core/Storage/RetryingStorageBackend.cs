using System.Runtime.CompilerServices;

namespace ShadowBackup.Storage;

/// <summary>
/// How often and how patiently <see cref="RetryingStorageBackend"/> retries: at most <paramref name="MaxAttempts"/>
/// attempts per operation, waiting <paramref name="InitialDelay"/> before the first retry and doubling the wait up to
/// <paramref name="MaxDelay"/>.
/// </summary>
public sealed record RetryPolicy(int MaxAttempts, TimeSpan InitialDelay, TimeSpan MaxDelay)
{
    /// <summary>Five attempts, 0.5 s to 8 s apart: rides out a NAS or Wi-Fi hiccup of about 15 seconds.</summary>
    public static RetryPolicy Default { get; } = new(MaxAttempts: 5, InitialDelay: TimeSpan.FromSeconds(0.5), MaxDelay: TimeSpan.FromSeconds(8));

    /// <summary>The wait before retry number <paramref name="retry"/> (1 for the first retry).</summary>
    public TimeSpan DelayBeforeRetry(int retry)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retry, 1);
        var factor = Math.Pow(2, Math.Min(retry - 1, 30));
        return TimeSpan.FromTicks((long)Math.Min(InitialDelay.Ticks * factor, MaxDelay.Ticks));
    }
}

/// <summary>
/// An <see cref="IStorageBackend"/> wrapper that retries operations failing with a transient error, with bounded
/// attempts and exponential backoff (<see cref="RetryPolicy"/>). Retrying is safe because every operation is idempotent:
/// a put that took effect before its error is repeated as an identical put-if-absent, a repeated delete of a missing
/// object is not an error, and an interrupted listing resumes after the last name it returned (names come in ordinal order).
/// When the attempts run out, the last error surfaces unchanged.
/// </summary>
public sealed class RetryingStorageBackend : IStorageBackend
{
    private readonly IStorageBackend _inner;
    private readonly Func<Exception, bool> _isTransient;
    private readonly RetryPolicy _policy;
    private readonly TimeProvider _time;

    /// <param name="inner">The backend whose operations are retried.</param>
    /// <param name="isTransient">Whether an error is worth retrying. Cancellation is never retried.</param>
    /// <param name="policy">The bound and backoff; <see cref="RetryPolicy.Default"/> when null.</param>
    /// <param name="timeProvider">The clock the backoff waits on; <see cref="TimeProvider.System"/> when null.</param>
    public RetryingStorageBackend(IStorageBackend inner, Func<Exception, bool> isTransient, RetryPolicy? policy = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(isTransient);
        _inner = inner;
        _isTransient = isTransient;
        _policy = policy ?? RetryPolicy.Default;
        ArgumentOutOfRangeException.ThrowIfLessThan(_policy.MaxAttempts, 1, nameof(policy));
        _time = timeProvider ?? TimeProvider.System;
    }

    public Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
        RetryAsync(token => _inner.PutIfAbsentAsync(name, content, token), cancellationToken);

    public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default) =>
        RetryAsync(token => _inner.GetAsync(name, token), cancellationToken);

    public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default) =>
        RetryAsync(token => _inner.GetRangeAsync(name, offset, length, token), cancellationToken);

    public Task DeleteAsync(string name, CancellationToken cancellationToken = default) =>
        RetryAsync(
            async token =>
            {
                await _inner.DeleteAsync(name, token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);

    public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string? last = null;
        for (var attempt = 1; ; attempt++)
        {
            var enumerator = _inner.ListAsync(prefix, cancellationToken).GetAsyncEnumerator(cancellationToken);
            try
            {
                while (true)
                {
                    string name;
                    try
                    {
                        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                        {
                            yield break;
                        }

                        name = enumerator.Current;
                    }
                    catch (Exception ex) when (ShouldRetry(ex, attempt, cancellationToken))
                    {
                        break;
                    }

                    // A resumed listing starts over; skip what the caller already has.
                    if (last is null || string.CompareOrdinal(name, last) > 0)
                    {
                        last = name;
                        yield return name;
                    }
                }
            }
            finally
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            await WaitAsync(attempt, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<T> RetryAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ShouldRetry(ex, attempt, cancellationToken))
            {
            }

            await WaitAsync(attempt, cancellationToken).ConfigureAwait(false);
        }
    }

    private bool ShouldRetry(Exception exception, int attempt, CancellationToken cancellationToken) =>
        attempt < _policy.MaxAttempts
        && exception is not OperationCanceledException
        && !cancellationToken.IsCancellationRequested
        && _isTransient(exception);

    private Task WaitAsync(int attempt, CancellationToken cancellationToken) =>
        Task.Delay(_policy.DelayBeforeRetry(attempt), _time, cancellationToken);
}
