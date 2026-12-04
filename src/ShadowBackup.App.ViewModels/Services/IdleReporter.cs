using System.Threading.Channels;

using Grpc.Core;

using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Services;

/// <summary>
/// The tray app's Idle reports (ADR 0020): after each handshake it opens <c>Presence.ReportIdle</c> and tells the
/// service how long the user's session has had no keyboard or mouse input, at once, every <see cref="ReportInterval"/>,
/// and as soon as the user comes back after being away. That is what the wait-for-idle condition of the user's plans
/// waits on. Disposing it closes the stream: the session no longer counts.
/// </summary>
/// <remarks>Only the tray app has one: an elevated instance runs window-only and sends no idle reports.</remarks>
public sealed class IdleReporter : IDisposable
{
    /// <summary>How often a report goes out while nothing changes.</summary>
    public static readonly TimeSpan ReportInterval = TimeSpan.FromSeconds(30);

    /// <summary>How often the session's input is looked at, to tell the service soon when the user came back.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    private readonly ServiceSession _session;
    private readonly ISessionInput _input;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly ITimer _timer;
    private Stream? _stream;
    private TimeSpan _sentIdle;
    private DateTimeOffset _sentAt;
    private bool _disposed;

    public IdleReporter(ServiceSession session, ISessionInput input, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(time);
        _session = session;
        _input = input;
        _time = time;
        _session.Live.Changed += OnLiveChanged;
        _timer = time.CreateTimer(_ => Check(), null, CheckInterval, CheckInterval);
        if (_session.Live.IsCurrent)
        {
            Open();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stream?.Dispose();
            _stream = null;
        }

        _session.Live.Changed -= OnLiveChanged;
        _timer.Dispose();
    }

    private void OnLiveChanged(object? sender, ServiceEvent e)
    {
        // The feed starts with the initial state after each handshake: connected (again), so report (again).
        if (e.EventCase == ServiceEvent.EventOneofCase.InitialState)
        {
            Open();
        }
    }

    /// <summary>Opens a new stream, closing the one before (the service it went to is gone), and reports at once.</summary>
    private void Open()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _stream?.Dispose();
            _stream = new Stream(new Presence.PresenceClient(_session.Channel).ReportIdle());
            SendLocked(_input.IdleTime);
        }
    }

    /// <summary>Reports when the last report is <see cref="ReportInterval"/> old, or when the user came back after being away.</summary>
    private void Check()
    {
        lock (_lock)
        {
            if (_stream is null || _stream.Broken)
            {
                return;
            }

            var idle = _input.IdleTime;
            var since = _time.GetUtcNow() - _sentAt;
            var cameBack = _sentIdle >= ReportInterval && idle + CheckInterval < _sentIdle + since;
            if (since >= ReportInterval || cameBack)
            {
                SendLocked(idle);
            }
        }
    }

    private void SendLocked(TimeSpan idle)
    {
        _sentIdle = idle;
        _sentAt = _time.GetUtcNow();
        _stream!.Send(new IdleReport { SessionId = _input.SessionId, IdleSeconds = (uint)Math.Clamp(idle.TotalSeconds, 0, uint.MaxValue) });
    }

    /// <summary>One <c>ReportIdle</c> call: reports are written one at a time, the latest replacing one not yet written.</summary>
    private sealed class Stream : IDisposable
    {
        private readonly AsyncClientStreamingCall<IdleReport, ReportIdleReply> _call;
        private readonly Channel<IdleReport> _reports = Channel.CreateBounded<IdleReport>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        private readonly CancellationTokenSource _closing = new();

        public Stream(AsyncClientStreamingCall<IdleReport, ReportIdleReply> call)
        {
            _call = call;
            _ = Task.Run(PumpAsync);
        }

        /// <summary>The service went away: nothing more is sent until the next handshake opens a new stream.</summary>
        public bool Broken { get; private set; }

        public void Send(IdleReport report) => _reports.Writer.TryWrite(report);

        public void Dispose()
        {
            _reports.Writer.TryComplete();
            _closing.Cancel();
            _call.Dispose();
            _closing.Dispose();
        }

        private async Task PumpAsync()
        {
            try
            {
                await foreach (var report in _reports.Reader.ReadAllAsync(_closing.Token).ConfigureAwait(false))
                {
                    await _call.RequestStream.WriteAsync(report, _closing.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidOperationException or ObjectDisposedException)
            {
                Broken = true;
            }
        }
    }
}
