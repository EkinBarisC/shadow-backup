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
/// and every ViewModel. What lives as long as the app (the session, the tray, toasts, idle reports, Home, which the tray
/// shows) is a singleton; the window's ViewModels are scoped to the window's content, which the app builds again in a
/// new scope when the user switches the language (<see cref="App"/>). Logs go to daily rolling JSON-lines files under <c>%LocalAppData%\ShadowBackup\logs</c>.
/// </summary>
internal static class AppHost
{
    /// <summary>The service's pipe for a side-by-side or test instance (as the CLI reads it); the installed service's otherwise.</summary>
    public const string PipeVariable = "SHADOW_BACKUP_PIPE";

    public static IHost Build(AppResources resources)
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
        services.AddSingleton<IStrings>(resources);
        services.AddSingleton<ILanguageSwitch>(resources);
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
        services.AddSingleton<IInstallerLauncher, ElevatedInstallerLauncher>();
        services.AddScoped<SettingsViewModel>();
        services.AddSingleton<HomeViewModel>();
        services.AddSingleton(new AppLogs(AppDataFolder.LogsDirectory));
        services.AddScoped<DiagnosticsViewModel>();
        services.AddScoped<ActivityViewModel>();
        services.AddSingleton<Pickers>();
        services.AddSingleton<IPickers>(provider => provider.GetRequiredService<Pickers>());
        services.AddSingleton<Confirmations>();
        services.AddSingleton<IConfirmations>(provider => provider.GetRequiredService<Confirmations>());
        services.AddScoped<PlansViewModel>();
        services.AddScoped<RepositoriesViewModel>();
        services.AddScoped<ShellViewModel>();
        services.AddScoped<RestoreViewModel>();
        services.AddSingleton<IVolumes, WindowsVolumes>();
        services.AddSingleton<IKnownFolders, WindowsKnownFolders>();
        services.AddScoped<SetupWizardViewModel>();
        services.AddSingleton<ISignInStore, StartAtSignIn>();
        services.AddSingleton(About);
        services.AddSingleton<TrayIcon>();
        services.AddSingleton<ITrayShell>(provider => provider.GetRequiredService<TrayIcon>());
        services.AddSingleton<TrayViewModel>();
        services.AddSingleton<ToastNotifier>();
        services.AddSingleton<ISessionInput, SessionInput>();
        services.AddSingleton<IdleReporter>();
        return builder.Build();
    }

    /// <summary>
    /// What Settings &gt; About shows: the version, and the license and third-party notices beside the exe (the MSI installs
    /// both; a development build has the license only).
    /// </summary>
    public static AppAbout About
    {
        get
        {
            var notices = Path.Combine(AppContext.BaseDirectory, NoticesFile);
            return new AppAbout(ProductVersion, Path.Combine(AppContext.BaseDirectory, LicenseFile), File.Exists(notices) ? notices : null);
        }
    }

    /// <summary>The app's license, beside the exe.</summary>
    public const string LicenseFile = "LICENSE.txt";

    /// <summary>The third-party notices, beside the exe (generated by the MSI build: Notices.ps1).</summary>
    public const string NoticesFile = "THIRD-PARTY-NOTICES.txt";

    /// <summary>The app's product version: the SemVer core, without a CI pre-release suffix or the source revision.</summary>
    public static string ProductVersion { get; } =
        typeof(AppHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', '-')[0] ?? "0.0.0";
}
