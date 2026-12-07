namespace ShadowBackup.Service.Scheduling;

/// <summary>
/// Where the scheduler learns how long a plan owner has been away from the PC (ADR 0020): the sessions where a reporter
/// (the tray app) is present for the owner, and how long each has had no keyboard or mouse input.
/// </summary>
internal interface IIdleSource
{
    /// <summary>Raised when a reporter connects, reports or goes away.</summary>
    event EventHandler? Changed;

    /// <summary>
    /// How long each session of <paramref name="ownerSid"/> with a reporter present has been idle now, one entry per
    /// session; empty when no session of the owner reports.
    /// </summary>
    IReadOnlyList<TimeSpan> IdleTimes(string ownerSid);
}

/// <summary>
/// The Idle reports of the tray apps connected through <c>Presence.ReportIdle</c>, in memory: a reporter counts from
/// its first report until its stream closes. Between reports a session's idle time grows with the clock; the tray app
/// reports at once when it goes down.
/// </summary>
internal sealed class IdleReports(TimeProvider time) : IIdleSource
{
    private readonly Lock _lock = new();
    private readonly List<Reporter> _reporters = [];

    public event EventHandler? Changed;

    /// <summary>A reporter for <paramref name="ownerSid"/> connected; it counts once it reports, until it is disposed.</summary>
    public Reporter Connect(string ownerSid) => new(this, ownerSid);

    public IReadOnlyList<TimeSpan> IdleTimes(string ownerSid)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            // Two reporters in one session (a second tray app) count as the session: its least idle one wins.
            return [.. _reporters
                .Where(r => string.Equals(r.OwnerSid, ownerSid, StringComparison.OrdinalIgnoreCase))
                .GroupBy(r => r.SessionId)
                .Select(session => session.Min(r => r.Idle + (now - r.ReportedAt)))];
        }
    }

    private void Update(Reporter reporter, uint sessionId, TimeSpan idle)
    {
        lock (_lock)
        {
            reporter.SessionId = sessionId;
            reporter.Idle = idle;
            reporter.ReportedAt = time.GetUtcNow();
            if (!_reporters.Contains(reporter))
            {
                _reporters.Add(reporter);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Remove(Reporter reporter)
    {
        bool removed;
        lock (_lock)
        {
            removed = _reporters.Remove(reporter);
        }

        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>One connected reporter: the tray app of one session.</summary>
    internal sealed class Reporter(IdleReports reports, string ownerSid) : IDisposable
    {
        public string OwnerSid { get; } = ownerSid;

        public uint SessionId { get; set; }

        public TimeSpan Idle { get; set; }

        public DateTimeOffset ReportedAt { get; set; }

        /// <summary>The session <paramref name="sessionId"/> has had no input for <paramref name="idle"/>.</summary>
        public void Report(uint sessionId, TimeSpan idle) => reports.Update(this, sessionId, idle);

        /// <summary>The reporter went away: its session no longer counts.</summary>
        public void Dispose() => reports.Remove(this);
    }
}
