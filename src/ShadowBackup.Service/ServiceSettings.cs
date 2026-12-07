using ShadowBackup.Contracts;

namespace ShadowBackup.Service;

/// <summary>The service's configuration, bound from the <c>ShadowBackup</c> section (appsettings.json, command line, environment).</summary>
internal sealed class ServiceSettings
{
    public const string SectionName = "ShadowBackup";

    /// <summary>The named pipe the gRPC server listens on. Tests run isolated instances on unique names.</summary>
    public string PipeName { get; set; } = ServiceEndpoint.DefaultPipeName;

    /// <summary>The folder for the service's state and logs. Defaults to <c>%ProgramData%\ShadowBackup</c>.</summary>
    public string DataDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ShadowBackup");

    /// <summary>
    /// Where Vss.Net records the shadow copy sets this service creates (<c>VssRequesterOptions.StateDirectory</c>), so
    /// orphans can be deleted at startup. Defaults to <c>%ProgramData%\Vss.Net</c>. The service locks it down like
    /// <see cref="DataDirectory"/>: a marker a standard user could plant there would make the service delete a set.
    /// </summary>
    public string VssStateDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Vss.Net");

    /// <summary>
    /// The GitHub Releases API of this repository, which the Update check asks for the latest release (ADR 0017). Only
    /// HTTPS is used, except to this PC's loopback, where tests serve a fake feed.
    /// </summary>
    public string ReleaseFeedUrl { get; set; } = "https://api.github.com/repos/EkinBarisC/shadow-backup/";

    /// <summary>
    /// The registry key where the MSI leaves its install-time choices for the service to apply at its next start
    /// (<see cref="Updates.InstallerOptions"/>): <c>UPDATECHECK=0</c> on a first install. Tests point it at a key of their own.
    /// </summary>
    public string InstallerOptionsKey { get; set; } = @"HKEY_LOCAL_MACHINE\SOFTWARE\Shadow Backup";

    /// <summary>Where the rolling log files go: <c>logs</c> under <see cref="DataDirectory"/>.</summary>
    public string LogDirectory => Path.Combine(DataDirectory, "logs");

    /// <summary>
    /// Where "Update now" downloads the MSI and msiexec writes its log: <c>Updates</c> under <see cref="DataDirectory"/>,
    /// which standard users may read but not change (<see cref="StateFolder.SecureUpdates"/>).
    /// </summary>
    public string UpdatesDirectory => Path.Combine(DataDirectory, StateFolder.UpdatesFolderName);

    /// <summary>The state database (ADR 0012): <c>state.db</c> under <see cref="DataDirectory"/>.</summary>
    public string DatabasePath => Path.Combine(DataDirectory, "state.db");

    /// <summary>The index cache (ADR 0012): <c>index.db</c> under <see cref="DataDirectory"/>; deleted and rebuilt when damaged.</summary>
    public string IndexPath => Path.Combine(DataDirectory, "index.db");
}
