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

    /// <summary>Where the rolling log files go: <c>logs</c> under <see cref="DataDirectory"/>.</summary>
    public string LogDirectory => Path.Combine(DataDirectory, "logs");
}
