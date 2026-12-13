using System.Security.Principal;

using CommunityToolkit.Mvvm.ComponentModel;

using Grpc.Core;
using Grpc.Net.Client;

using Microsoft.Extensions.Logging;

using ShadowBackup.Client;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Services;

/// <summary>How the app reaches the service.</summary>
public sealed record ServiceSessionOptions
{
    /// <summary>The service's pipe; the installed service's by default.</summary>
    public string PipeName { get; init; } = ServiceEndpoint.DefaultPipeName;

    /// <summary>The account the pipe's server must run as: LocalSystem, as installed.</summary>
    public SecurityIdentifier ServiceAccount { get; init; } = ServiceChannel.LocalSystem;

    /// <summary>The app's product version, sent in the handshake for the service's logs.</summary>
    public string ClientVersion { get; init; } = "unknown";

    /// <summary>The protocol the app speaks. Only tests change it, to see a mismatch.</summary>
    public uint ProtocolVersion { get; init; } = ServiceProtocol.Version;

    /// <summary>How long one attempt waits for the pipe.</summary>
    public TimeSpan ConnectTimeout { get; init; } = ServiceChannel.DefaultConnectTimeout;

    /// <summary>The wait before the first retry after losing the service; it doubles up to <see cref="MaxRetryDelay"/>.</summary>
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>What the service control manager says about the installed service, to explain an unanswered pipe.</summary>
    public Func<InstalledServiceState> QueryInstalledService { get; init; } = InstalledService.Query;
}

/// <summary>What the handshake told the app about the service.</summary>
/// <param name="Version">The service's product version.</param>
/// <param name="CallerIsAdministrator">Whether the service treats this user as an administrator.</param>
/// <param name="ActiveRuns">How many of the runs this user may see are in progress.</param>
public sealed record ServiceStatus(string Version, bool CallerIsAdministrator, int ActiveRuns);

/// <summary>
/// The app's one connection to the service. It owns the gRPC channel (<see cref="ServiceChannel"/>, with its pipe-owner
/// check), makes the handshake, follows the service's event feed (<c>Events.Watch</c>) into <see cref="Live"/>, notices
/// when the service goes away (the feed ends) and reconnects with backoff, in the background. <see cref="State"/>,
/// <see cref="Status"/> and <see cref="Live"/> change on the synchronization context <see cref="Start"/> was called on
/// (the UI thread in the app), so ViewModels bind to them directly. ViewModels make their calls on <see cref="Channel"/>.
/// </summary>
public sealed partial class ServiceSession : ObservableObject, IAsyncDisposable
{
    /// <summary>How long a handshake may take once the pipe is open, so a hung service reads as lost, not as connected.</summary>
    private static readonly TimeSpan HandshakeAllowance = TimeSpan.FromSeconds(10);

    private readonly ServiceSessionOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ServiceSession> _logger;
    private readonly CancellationTokenSource _stopping = new();
    private SynchronizationContext? _context;
    private Task _loop = Task.CompletedTask;
    private int _disposed;
    private ServiceConnectionState _state = ServiceConnectionState.Connecting;
    private ServiceStatus? _status;

    // Only the background loop touches it: each change of state is logged once.
    private ServiceConnectionState? _lastLogged;

    /// <param name="options">Where the service is and how to reach it.</param>
    /// <param name="time">The clock of retries and handshakes.</param>
    /// <param name="logger">Where connection changes are logged.</param>
    /// <param name="progressClock">The clock <see cref="Live"/> times runs' progress on (time left); <paramref name="time"/> when <see langword="null"/>.</param>
    public ServiceSession(ServiceSessionOptions options, TimeProvider time, ILogger<ServiceSession> logger, TimeProvider? progressClock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _time = time;
        Live = new LiveState(progressClock ?? time);
        _logger = logger;
        Channel = ServiceChannel.Create(options.PipeName, options.ConnectTimeout, options.ServiceAccount);
    }

    /// <summary>The channel to the service. It opens the pipe again by itself after the service comes back.</summary>
    public GrpcChannel Channel { get; }

    /// <summary>The runs, plans and repositories the service's event feed reports; changed on the UI thread.</summary>
    public LiveState Live { get; }

    /// <summary>Where the app stands with the service.</summary>
    public ServiceConnectionState State
    {
        get => _state;
        private set => SetProperty(ref _state, value);
    }

    /// <summary>What the last handshake said; <see langword="null"/> while the service is not reached.</summary>
    public ServiceStatus? Status
    {
        get => _status;
        private set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(IsAdministrator));
            }
        }
    }

    /// <summary>Whether the service treats this user as an administrator (<see langword="false"/> while it is not reached).</summary>
    public bool IsAdministrator => Status?.CallerIsAdministrator == true;

    /// <summary>Starts connecting in the background. Changes are raised on the caller's synchronization context.</summary>
    public void Start()
    {
        _context = SynchronizationContext.Current;
        _loop = Task.Run(() => RunAsync(_stopping.Token));
    }

    /// <summary>Stops the session. A second call does nothing: the app ends it, then its host disposes it again.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        Channel.Dispose();
        _stopping.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var client = new ServiceInfo.ServiceInfoClient(Channel);
        var retryDelay = _options.InitialRetryDelay;
        while (!cancellationToken.IsCancellationRequested)
        {
            ServiceConnectionState state;
            try
            {
                var reply = await client.GetInfoAsync(
                    ServiceConnection.Handshake(_options.ClientVersion, _options.ProtocolVersion),
                    deadline: DateTime.UtcNow + _options.ConnectTimeout + HandshakeAllowance,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                state = ServiceConnection.StateAfter(reply, _options.ProtocolVersion);
                Publish(state, state == ServiceConnectionState.Connected ? new ServiceStatus(reply.Version, reply.CallerIsAdministrator, reply.Running.Count) : null);
                if (state != _lastLogged)
                {
                    LogState(_logger, state, reply.Version, reply.ProtocolVersion);
                }
            }
            catch (RpcException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // A failure that reached the service (it stopped mid-call, for example) is a lost connection too.
                state = ServiceConnection.StateAfter(ex, _options.QueryInstalledService) ?? ServiceConnectionState.Connecting;
                Publish(state, null);
                if (state != _lastLogged)
                {
                    LogUnreachable(_logger, state, ex);
                }
            }
            catch (RpcException) when (cancellationToken.IsCancellationRequested)
            {
                // Disposed during a handshake.
                return;
            }

            _lastLogged = state;
            if (state == ServiceConnectionState.Connected)
            {
                retryDelay = _options.InitialRetryDelay;
                if (!await FollowFeedAsync(cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                // The feed ended: the service went away (or stops). The next handshake tells which.
                await Task.Delay(_options.InitialRetryDelay, _time, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await Task.Delay(retryDelay, _time, cancellationToken).ConfigureAwait(false);
                retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, _options.MaxRetryDelay.Ticks));
            }
        }
    }

    /// <summary>
    /// Follows the event feed until it ends, applying each event to <see cref="Live"/> on the UI thread. Returns
    /// <see langword="false"/> when the session is disposed, <see langword="true"/> when the feed ended or failed.
    /// </summary>
    private async Task<bool> FollowFeedAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var call = new Events.EventsClient(Channel).Watch(new WatchEventsRequest(), cancellationToken: cancellationToken);
            while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
            {
                var serviceEvent = call.ResponseStream.Current;
                OnUi(() => Apply(serviceEvent));
            }
        }
        catch (RpcException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (RpcException ex)
        {
            LogFeedEnded(_logger, ex);
        }

        OnUi(Live.Lost);
        return !cancellationToken.IsCancellationRequested;
    }

    private void Apply(ServiceEvent serviceEvent)
    {
        Live.Apply(serviceEvent);
        if (Status is { } status && status.ActiveRuns != Live.ActiveRuns.Count)
        {
            Status = status with { ActiveRuns = Live.ActiveRuns.Count };
        }
    }

    private void OnUi(Action action)
    {
        if (_context is null)
        {
            action();
        }
        else
        {
            _context.Post(_ => action(), null);
        }
    }

    private void Publish(ServiceConnectionState state, ServiceStatus? status)
    {
        void Apply()
        {
            State = state;
            Status = status;
        }

        if (_context is null)
        {
            Apply();
        }
        else
        {
            _context.Post(_ => Apply(), null);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Service connection: {State} (service {Version}, protocol {Protocol})")]
    private static partial void LogState(ILogger logger, ServiceConnectionState state, string version, uint protocol);

    [LoggerMessage(Level = LogLevel.Information, Message = "The service's event feed ended")]
    private static partial void LogFeedEnded(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Service connection: {State}")]
    private static partial void LogUnreachable(ILogger logger, ServiceConnectionState state, Exception exception);
}
