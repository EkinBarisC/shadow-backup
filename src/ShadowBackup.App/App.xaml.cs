using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App;

/// <summary>
/// Starts the host, the <see cref="ServiceSession"/> and the main window. The tray app (not elevated) also starts the
/// tray icon and its toasts, keeps running when its window is closed, and starts hidden with <c>--tray</c>; a second
/// launch (redirected here by <see cref="Program"/>) or a click on the icon shows the window. A toast click that launched
/// the app, or reached it, is handed to the shell, which opens the screen the toast is about.
/// </summary>
public partial class App : Application
{
    private readonly AppLaunch _launch = Program.Launch;
    private IHost? _host;
    private MainWindow? _window;
    private DispatcherQueue? _dispatcher;
    private bool _exiting;

    public App()
    {
        InitializeComponent();
        if (_launch.HasTray)
        {
            // The tray app lives on without a window; it ends from the tray's "Exit".
            DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        }
    }

    /// <summary>The app's services, for views that resolve their ViewModel.</summary>
    public static IServiceProvider Services => ((App)Current)._host?.Services ?? throw new InvalidOperationException("The app has not started.");

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _host = AppHost.Build();
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        var services = _host.Services;

        // Resolved on the UI thread: the session raises its changes here, and notifications dispatch clicks here.
        var shell = services.GetRequiredService<ShellViewModel>();
        _ = services.GetRequiredService<INotifications>();
        services.GetRequiredService<ServiceSession>().Start();

        _window = new MainWindow(shell, services.GetRequiredService<IStrings>());
        services.GetRequiredService<Pickers>().Owner = _window;
        services.GetRequiredService<Confirmations>().Owner = _window;
        if (_launch.HasTray)
        {
            StartTray(services);
            _window.AppWindow.Closing += OnClosing;
        }
        else
        {
            _window.Closed += async (_, _) => await ShutDownAsync();
        }

        Program.Redirected.Attach(OnRedirected);
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        if (_launch.ShowsWindowAtStart || activation.Kind == ExtendedActivationKind.AppNotification)
        {
            ShowWindow();
        }

        if (activation is { Kind: ExtendedActivationKind.AppNotification, Data: AppNotificationActivatedEventArgs toast })
        {
            shell.Activate(AppNotifications.ActivationOf(toast));
        }
    }

    private void StartTray(IServiceProvider services)
    {
        var icon = services.GetRequiredService<TrayIcon>();
        icon.Activated += (_, _) => ShowWindow();
        var tray = services.GetRequiredService<TrayViewModel>();
        tray.OpenRequested += (_, _) => ShowWindow();
        tray.ExitRequested += async (_, _) => await ExitAsync();
        _ = services.GetRequiredService<ToastNotifier>();

        // The service's wait-for-idle condition counts this session from here on (ADR 0020).
        _ = services.GetRequiredService<IdleReporter>();
    }

    /// <summary>Closing the tray app's window hides it: the app stays in the tray.</summary>
    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_exiting)
        {
            args.Cancel = true;
            sender.Hide();
        }
    }

    private void ShowWindow()
    {
        if (_window is null)
        {
            return;
        }

        _window.AppWindow.Show();
        _window.Activate();
    }

    /// <summary>
    /// Another launch was redirected to this instance: a toast click opens what it is about; any launch but the sign-in
    /// entry's shows the window.
    /// </summary>
    private void OnRedirected(AppActivationArguments args) => _dispatcher?.TryEnqueue(() =>
    {
        if (args is { Kind: ExtendedActivationKind.AppNotification, Data: AppNotificationActivatedEventArgs toast })
        {
            ShowWindow();
            _host?.Services.GetRequiredService<ShellViewModel>().Activate(AppNotifications.ActivationOf(toast));
        }
        else if (!(args.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch
            && AppLaunch.Of(launch.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries), isElevated: false).StartInTray))
        {
            ShowWindow();
        }
    });

    /// <summary>
    /// Ends the app the tidy way: the host is disposed first (the tray icon leaves the notification area, the session
    /// and toasts close), then the app exits. The tray's "Exit" and "Restart as administrator" end it this way.
    /// </summary>
    internal async Task ExitAsync()
    {
        _exiting = true;
        await ShutDownAsync();
        Exit();
    }

    private async Task ShutDownAsync()
    {
        if (_host is not { } host)
        {
            return;
        }

        _host = null;
        Program.Redirected.Detach();
        // Disposing the host disposes the tray icon, the toasts and the notification registration.
        await host.Services.GetRequiredService<ServiceSession>().DisposeAsync();
        host.Dispose();
    }
}
