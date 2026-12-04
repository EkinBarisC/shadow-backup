using System.ServiceProcess;

using ShadowBackup.Contracts;

namespace ShadowBackup.Client;

/// <summary>
/// What the service control manager knows about the installed Shadow Backup service. Clients (the CLI and the app) ask it
/// to explain a pipe nothing answers on (<see cref="ServiceConnection.StateAfter(Exception, Func{InstalledServiceState})"/>);
/// it lives here, not in Contracts, so Contracts stays the wire types only (ADR 0009).
/// </summary>
public static class InstalledService
{
    /// <summary>Asks the service control manager about the installed service.</summary>
    public static InstalledServiceState Query()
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
