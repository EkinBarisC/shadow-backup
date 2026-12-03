using System.Reflection;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Serilog;
using Serilog.Formatting.Compact;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App;

/// <summary>
/// The app's composition root (Generic Host DI, ADR 0011): the shell-edge implementations, the <see cref="ServiceSession"/>
/// and every ViewModel. Logs go to daily rolling JSON-lines files under <c>%LocalAppData%\ShadowBackup\logs</c>.
/// </summary>
internal static class AppHost
{
    /// <summary>The service's pipe for a side-by-side or test instance (as the CLI reads it); the installed service's otherwise.</summary>
    public const string PipeVariable = "SHADOW_BACKUP_PIPE";

    public static IHost Build()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Logging.AddSerilog(
            new LoggerConfiguration()
                .MinimumLevel.Information()
                .MinimumLevel.Override("Grpc", Serilog.Events.LogEventLevel.Warning)
                .WriteTo.File(
                    new CompactJsonFormatter(),
                    Path.Combine(AppDataFolder.LogsDirectory, "app-.log"),
                    rollingInterval: RollingInterval.Day,
                    fileSizeLimitBytes: 16 * 1024 * 1024,
                    rollOnFileSizeLimit: true,
                    retainedFileCountLimit: 31)
                .CreateLogger(),
            dispose: true);

        var services = builder.Services;
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new ServiceSessionOptions
        {
            PipeName = Environment.GetEnvironmentVariable(PipeVariable) is { Length: > 0 } pipe ? pipe : ServiceEndpoint.DefaultPipeName,
            ClientVersion = ProductVersion,
        });
        services.AddSingleton<ServiceSession>();
        services.AddSingleton<IStrings, ResourceStrings>();
        // An elevated instance is window-only: no toasts (and no tray or idle reports).
        var elevation = new WindowsElevation();
        services.AddSingleton<IElevation>(elevation);
        if (elevation.IsElevated)
        {
            services.AddSingleton<INotifications, WindowOnlyNotifications>();
        }
        else
        {
            services.AddSingleton<INotifications, AppNotifications>();
        }

        services.AddSingleton<IPrinter, NotepadPrinter>();
        services.AddSingleton<IAppSettingsStore>(new JsonAppSettingsStore(AppDataFolder.SettingsFile));
        services.AddSingleton<IClipboard, WindowsClipboard>();
        services.AddSingleton<ILauncher, ShellLauncher>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<HomeViewModel>();
        services.AddSingleton<SaveFilePicker>();
        services.AddSingleton<ISaveFilePicker>(provider => provider.GetRequiredService<SaveFilePicker>());
        services.AddSingleton(new AppLogs(AppDataFolder.LogsDirectory));
        services.AddSingleton<DiagnosticsViewModel>();
        services.AddSingleton<ActivityViewModel>();
        services.AddSingleton<Pickers>();
        services.AddSingleton<IPickers>(provider => provider.GetRequiredService<Pickers>());
        services.AddSingleton<PlansViewModel>();
        services.AddSingleton<RepositoriesViewModel>();
        services.AddSingleton<ShellViewModel>();
        services.AddSingleton<RestoreViewModel>();
        services.AddSingleton<IVolumes, WindowsVolumes>();
        services.AddSingleton<IKnownFolders, WindowsKnownFolders>();
        services.AddSingleton<SetupWizardViewModel>();
        services.AddSingleton<IStartAtSignIn, StartAtSignIn>();
        services.AddSingleton<TrayIcon>();
        services.AddSingleton<ITrayShell>(provider => provider.GetRequiredService<TrayIcon>());
        services.AddSingleton<TrayViewModel>();
        services.AddSingleton<ToastNotifier>();
        services.AddSingleton<ISessionInput, SessionInput>();
        services.AddSingleton<IdleReporter>();
        return builder.Build();
    }

    /// <summary>The app's product version without the source-revision suffix.</summary>
    public static string ProductVersion { get; } =
        typeof(AppHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
}
