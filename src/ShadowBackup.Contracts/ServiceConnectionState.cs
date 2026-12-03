using System.Runtime.Versioning;
using System.ServiceProcess;

namespace ShadowBackup.Contracts;

/// <summary>
/// Where a client stands with the service. Every client (the CLI and the app) names its situation with these states
/// through <see cref="ServiceConnection"/>, so both report the same thing and say what to do about it in their own words.
/// </summary>
public enum ServiceConnectionState
{
    /// <summary>Trying to reach the service (at start, or again after losing it).</summary>
    Connecting,

    /// <summary>The handshake succeeded: the service answers and speaks this client's protocol.</summary>
    Connected,

    /// <summary>Nothing answers and the service is not installed on this PC.</summary>
    NotInstalled,

    /// <summary>Nothing answers and the installed service is stopped (or starting, stopping, paused).</summary>
    NotRunning,

    /// <summary>The installed service is running but does not answer on the pipe (another pipe name, or hung).</summary>
    NotAnswering,

    /// <summary>The pipe refused this account: it is not in "Shadow Backup Users" (or has not signed in again since).</summary>
    NotAMember,

    /// <summary>The pipe is served by another account than the service's; nothing was sent to it.</summary>
    NotTheService,

    /// <summary>The service answers but speaks another protocol version (a half-finished update).</summary>
    ProtocolMismatch,
}

/// <summary>What the service control manager knows about the Shadow Backup service.</summary>
public enum InstalledServiceState
{
    NotInstalled,
    Stopped,
    Starting,
    Running,
    Stopping,

    /// <summary>Paused, pausing or continuing.</summary>
    Paused,
}

/// <summary>
/// The rules that turn what happened on a connection attempt into a <see cref="ServiceConnectionState"/>: the shared
/// type the CLI and the app both use, so they never disagree about why the service cannot be reached.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ServiceConnection
{
    /// <summary>The handshake request a client sends first.</summary>
    /// <param name="clientVersion">The client's product version, for the service's logs.</param>
    /// <param name="protocolVersion">The protocol the client speaks; <see cref="ServiceProtocol.Version"/> when omitted.</param>
    public static GetInfoRequest Handshake(string clientVersion, uint? protocolVersion = null) =>
        new() { ProtocolVersion = protocolVersion ?? ServiceProtocol.Version, ClientVersion = clientVersion };

    /// <summary>The state after a handshake that reached the service: connected, unless the protocols differ.</summary>
    /// <param name="reply">The service's handshake reply.</param>
    /// <param name="protocolVersion">The protocol the client speaks; <see cref="ServiceProtocol.Version"/> when omitted.</param>
    public static ServiceConnectionState StateAfter(GetInfoReply reply, uint? protocolVersion = null)
    {
        ArgumentNullException.ThrowIfNull(reply);
        return reply.ProtocolVersion == (protocolVersion ?? ServiceProtocol.Version)
            ? ServiceConnectionState.Connected
            : ServiceConnectionState.ProtocolMismatch;
    }

    /// <summary>
    /// The state a call that threw <paramref name="exception"/> leaves the client in, or <see langword="null"/> when the
    /// call reached the service (it failed for another reason). When nothing answered, <paramref name="queryInstalledService"/>
    /// tells apart a service that is not installed, not running or not answering.
    /// </summary>
    public static ServiceConnectionState? StateAfter(Exception exception, Func<InstalledServiceState> queryInstalledService)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(queryInstalledService);
        return ServiceChannel.ClassifyFailure(exception) switch
        {
            ServiceConnectionFailure.AccessDenied => ServiceConnectionState.NotAMember,
            ServiceConnectionFailure.NotTheService => ServiceConnectionState.NotTheService,
            ServiceConnectionFailure.NotListening => queryInstalledService() switch
            {
                InstalledServiceState.NotInstalled => ServiceConnectionState.NotInstalled,
                InstalledServiceState.Running => ServiceConnectionState.NotAnswering,
                _ => ServiceConnectionState.NotRunning,
            },
            _ => null,
        };
    }

    /// <summary>Asks the service control manager about the installed service.</summary>
    public static InstalledServiceState QueryInstalledService()
    {
        try
        {
            using var controller = new ServiceController(ServiceEndpoint.ServiceName);
            return controller.Status switch
            {
                ServiceControllerStatus.Stopped => InstalledServiceState.Stopped,
                ServiceControllerStatus.StartPending => InstalledServiceState.Starting,
                ServiceControllerStatus.Running => InstalledServiceState.Running,
                ServiceControllerStatus.StopPending => InstalledServiceState.Stopping,
                _ => InstalledServiceState.Paused,
            };
        }
        catch (InvalidOperationException)
        {
            // The service does not exist (or the SCM refused to say, which for a client is the same thing).
            return InstalledServiceState.NotInstalled;
        }
    }
}
