using System.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

using ShadowBackup.App.Shell;

using Windows.ApplicationModel.DataTransfer;

namespace ShadowBackup.App;

/// <summary>
/// Toasts through Windows App SDK <c>AppNotifications</c>. For this unpackaged app, <see cref="AppNotificationManager.Register()"/>
/// registers an AUMID and a COM activator for the exe under the user's registry hive, so a click reaches a running app
/// (<see cref="AppNotificationManager.NotificationInvoked"/>) or launches it with the toast's arguments.
/// </summary>
internal sealed partial class AppNotifications : INotifications, IDisposable
{
    /// <summary>The toast argument that carries <see cref="Toast.Activation"/>.</summary>
    public const string ActivationArgument = "activation";

    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private readonly ILogger<AppNotifications> _logger;

    public AppNotifications(ILogger<AppNotifications> logger)
    {
        _logger = logger;
        // The handler must be in place before Register, or a click that launched the app is lost.
        AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
        AppNotificationManager.Default.Register();
    }

    public event EventHandler<ToastActivatedEventArgs>? Activated;

    public void Show(Toast toast)
    {
        ArgumentNullException.ThrowIfNull(toast);
        var builder = new AppNotificationBuilder()
            .AddArgument(ActivationArgument, toast.Activation)
            .AddText(toast.Title);
        if (toast.Body.Length > 0)
        {
            builder.AddText(toast.Body);
        }

        foreach (var button in toast.Buttons)
        {
            builder.AddButton(new AppNotificationButton(button.Text).AddArgument(ActivationArgument, button.Activation));
        }

        AppNotificationManager.Default.Show(builder.BuildNotification());
    }

    /// <summary>The activation a toast click carries, from its arguments.</summary>
    public static string? ActivationOf(AppNotificationActivatedEventArgs args) =>
        args.Arguments.TryGetValue(ActivationArgument, out var activation) ? activation : null;

    public void Dispose()
    {
        AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked;
        AppNotificationManager.Default.Unregister();
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        // Raised on a background thread; ViewModels live on the UI thread.
        var activation = ActivationOf(args);
        LogInvoked(_logger, activation);
        if (activation is not null)
        {
            _dispatcher.TryEnqueue(() => Activated?.Invoke(this, new ToastActivatedEventArgs(activation)));
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "A toast was clicked (activation {Activation})")]
    private static partial void LogInvoked(ILogger logger, string? activation);
}

/// <summary>The Windows clipboard.</summary>
internal sealed class WindowsClipboard : IClipboard
{
    public void SetText(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }
}

/// <summary>Opens files with their associated app through the shell.</summary>
internal sealed class ShellLauncher : ILauncher
{
    public void OpenWithDefaultApp(string path)
    {
        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    public void ShowInFolder(string path)
    {
        var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        start.ArgumentList.Add($"/select,{path}");
        using var process = Process.Start(start);
    }
}
