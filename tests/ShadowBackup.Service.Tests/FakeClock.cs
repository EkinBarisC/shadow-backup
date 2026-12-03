namespace ShadowBackup.Service.Tests;

/// <summary>
/// A <see cref="TimeProvider"/> a test moves by hand, in a local time zone it picks. The wall clock (<see cref="GetUtcNow"/>)
/// and the timers' clock move together on <see cref="Advance"/>; <see cref="SetClock"/> moves only the wall clock, as
/// changing the system time or sleeping (timers do not run while the PC sleeps) does. Timer callbacks run on the
/// thread pool, never on the test's thread.
/// </summary>
internal sealed class FakeClock(DateTimeOffset start, TimeZoneInfo zone) : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _now = start;
    private long _elapsedTicks;

    public override TimeZoneInfo LocalTimeZone => zone;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>When the earliest pending timer fires; <see langword="null"/> when none is pending.</summary>
    public TimeSpan? NextTimerIn
    {
        get
        {
            lock (_lock)
            {
                var due = _timers.Where(t => t.DueTicks is not null).Min(t => t.DueTicks);
                return due is { } ticks ? TimeSpan.FromTicks(Math.Max(0, ticks - _elapsedTicks)) : null;
            }
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _now;
        }
    }

    public override long GetTimestamp()
    {
        lock (_lock)
        {
            return _elapsedTicks;
        }
    }

    /// <summary>Moves time forward by <paramref name="by"/> and fires every timer that comes due (at most up to then).</summary>
    public void Advance(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        List<FakeTimer> due;
        lock (_lock)
        {
            _now += by;
            _elapsedTicks += by.Ticks;
            due = [.. _timers.Where(t => t.DueTicks <= _elapsedTicks)];
        }

        foreach (var timer in due)
        {
            timer.Fire();
        }
    }

    /// <summary>Sets the wall clock to <paramref name="now"/> without moving the timers' clock.</summary>
    public void SetClock(DateTimeOffset now)
    {
        lock (_lock)
        {
            _now = now;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        lock (_lock)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class FakeTimer(FakeClock clock, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        /// <summary>When it fires next, on the timers' clock; <see langword="null"/> when stopped.</summary>
        public long? DueTicks { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._lock)
            {
                DueTicks = dueTime == Timeout.InfiniteTimeSpan ? null : clock._elapsedTicks + Math.Max(0, dueTime.Ticks);
                _period = period;
            }

            if (dueTime == TimeSpan.Zero)
            {
                Fire();
            }

            return true;
        }

        public void Fire()
        {
            lock (clock._lock)
            {
                if (DueTicks is null)
                {
                    return;
                }

                DueTicks = _period == Timeout.InfiniteTimeSpan || _period == TimeSpan.Zero ? null : DueTicks + _period.Ticks;
            }

            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }

        public void Dispose()
        {
            lock (clock._lock)
            {
                DueTicks = null;
                clock._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
