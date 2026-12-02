using System.ServiceProcess;

using ShadowBackup.Contracts;

namespace ShadowBackup.Cli;

/// <summary>What the service control manager knows about the Shadow Backup service.</summary>
internal enum InstalledServiceState
{
    NotInstalled,
    Stopped,
    Starting,
    Running,
    Stopping,

    /// <summary>Paused, pausing or continuing.</summary>
    Paused,
}

/// <summary>Asks the service control manager about the installed service. Used only to explain why the service cannot be reached.</summary>
internal static class InstalledService
{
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
