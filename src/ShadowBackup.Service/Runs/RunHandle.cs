using System.Threading.Channels;

using ShadowBackup.Service.State;

namespace ShadowBackup.Service.Runs;

/// <summary>
/// A run in progress, as clients watch and control it: its record as it started, its latest progress (fanned out to
/// every attached client), cancellation, and the finished run once it ends.
/// </summary>
internal sealed class RunHandle : IProgress<BackupProgress>, IProgress<RestoreProgress>, IProgress<VerifyProgress>, IProgress<PruneProgress>, IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<Channel<object>> _watchers = [];
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TaskCompletionSource<FinishedRun> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RunMetrics _metrics;
    private object? _latest;
    private bool _finished;

    public RunHandle(RunRecord started, RunMetrics metrics)
    {
        Started = started;
        _metrics = metrics;
    }

    /// <summary>The run's record as it was when it started (status Running).</summary>
    public RunRecord Started { get; }

    public Guid Id => Started.Id;

    public string OwnerSid => Started.OwnerSid;

    /// <summary>Cancelled when a client cancels the run or the service stops.</summary>
    public CancellationToken Token => _cancellation.Token;

    /// <summary>Whether the service stopped the run because it is shutting down (it ends Interrupted, not Cancelled).</summary>
    public bool Interrupted { get; private set; }

    /// <summary>The latest progress it reported (a <see cref="BackupProgress"/>, <see cref="RestoreProgress"/>, <see cref="VerifyProgress"/> or <see cref="PruneProgress"/>); <see langword="null"/> before any.</summary>
    public object? LatestProgress
    {
        get
        {
            lock (_lock)
            {
                return _latest;
            }
        }
    }

    /// <summary>Completes with the run as recorded in history, with its warnings, when it ends.</summary>
    public Task<FinishedRun> Ended => _ended.Task;

    /// <summary>Asks the run to stop; it ends Cancelled. Does nothing once it ended.</summary>
    public void Cancel() => CancelUnlessFinished(interrupted: false);

    /// <summary>Stops the run because the service is stopping; it ends Interrupted. Does nothing once it ended.</summary>
    public void Interrupt() => CancelUnlessFinished(interrupted: true);

    private void CancelUnlessFinished(bool interrupted)
    {
        lock (_lock)
        {
            if (_finished)
            {
                return;
            }

            Interrupted |= interrupted;
        }

        // Outside the lock: cancellation callbacks run synchronously and may report progress.
        try
        {
            _cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It ended in between.
        }
    }

    /// <summary>
    /// The run's progress from now on: the latest value first, then newer ones (values a slow watcher has not read yet
    /// are replaced by newer ones). Completes when the run ends. Dispose the subscription to stop watching.
    /// </summary>
    public ProgressSubscription Watch()
    {
        var channel = Channel.CreateBounded<object>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (_lock)
        {
            if (_latest is { } latest)
            {
                channel.Writer.TryWrite(latest);
            }

            if (_finished)
            {
                channel.Writer.TryComplete();
            }
            else
            {
                _watchers.Add(channel);
            }
        }

        return new ProgressSubscription(this, channel);
    }

    public void Report(BackupProgress value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_lock)
        {
            var bytesRead = value.BytesRead - ((_latest as BackupProgress)?.BytesRead ?? 0);
            if (bytesRead > 0)
            {
                _metrics.BytesRead(bytesRead);
            }

            Publish(value);
        }
    }

    public void Report(RestoreProgress value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_lock)
        {
            Publish(value);
        }
    }

    public void Report(VerifyProgress value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_lock)
        {
            Publish(value);
        }
    }

    public void Report(PruneProgress value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_lock)
        {
            Publish(value);
        }
    }

    /// <summary>Makes <paramref name="value"/> the latest progress and hands it to every watcher. Call under the lock.</summary>
    private void Publish(object value)
    {
        _latest = value;
        foreach (var watcher in _watchers)
        {
            watcher.Writer.TryWrite(value);
        }
    }

    /// <summary>Ends the run: every watcher's progress completes and <see cref="Ended"/> completes with <paramref name="finished"/>.</summary>
    public void Finish(FinishedRun finished)
    {
        lock (_lock)
        {
            _finished = true;
            foreach (var watcher in _watchers)
            {
                watcher.Writer.TryComplete();
            }

            _watchers.Clear();
        }

        Dispose();
        _ended.TrySetResult(finished);
    }

    /// <summary>Releases the cancellation source; <see cref="Finish"/> does it. Cancelling afterwards does nothing.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _finished = true;
        }

        _cancellation.Dispose();
    }

    private void Unwatch(Channel<object> channel)
    {
        lock (_lock)
        {
            _watchers.Remove(channel);
        }
    }

    /// <summary>One client watching a run's progress.</summary>
    internal sealed class ProgressSubscription(RunHandle run, Channel<object> channel) : IDisposable
    {
        /// <summary>The run's progress: a <see cref="BackupProgress"/>, <see cref="RestoreProgress"/>, <see cref="VerifyProgress"/> or <see cref="PruneProgress"/>, by its kind.</summary>
        public ChannelReader<object> Progress => channel.Reader;

        public void Dispose() => run.Unwatch(channel);
    }
}

/// <summary>A run as it ended and was recorded in history, with every warning in order.</summary>
internal sealed record FinishedRun(RunRecord Run, IReadOnlyList<RunWarningRecord> Warnings)
{
    /// <summary>
    /// The event carrying what a verify, forget or prune found or did, sent to the clients watching it end; not part of
    /// history, so a run replayed from history has none.
    /// </summary>
    public Contracts.RunEvent? Report { get; init; }
}
