using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App;

/// <summary>
/// Starts the host, the <see cref="ServiceSession"/> and the main window. A toast click that launched the app is handed
/// to the shell, which opens the screen the toast is about.
/// </summary>
public partial class App : Application
{
    private IHost? _host;
    private MainWindow? _window;

    public App() => InitializeComponent();

    /// <summary>The app's services, for views that resolve their ViewModel.</summary>
    /// <summary>The main window's ID, which owns the file and folder pickers.</summary>
    internal static Microsoft.UI.WindowId MainWindowId => ((App)Current)._window?.AppWindow.Id ?? throw new InvalidOperationException("The window is not open.");

    public static IServiceProvider Services => ((App)Current)._host?.Services ?? throw new InvalidOperationException("The app has not started.");

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _host = AppHost.Build();

        // Resolved on the UI thread: the session raises its changes here, and notifications dispatch clicks here.
        var shell = _host.Services.GetRequiredService<ShellViewModel>();
        var notifications = (AppNotifications)_host.Services.GetRequiredService<INotifications>();
        _host.Services.GetRequiredService<ServiceSession>().Start();

        _window = new MainWindow(shell, _host.Services.GetRequiredService<IStrings>());
        _window.Closed += async (_, _) =>
        {
            notifications.Dispose();
            await _host.Services.GetRequiredService<ServiceSession>().DisposeAsync();
            _host.Dispose();
        };
        _window.Activate();

        if (AppInstance.GetCurrent().GetActivatedEventArgs() is { Kind: ExtendedActivationKind.AppNotification, Data: AppNotificationActivatedEventArgs toast })
        {
            shell.Activate(AppNotifications.ActivationOf(toast));
        }
    }
}
