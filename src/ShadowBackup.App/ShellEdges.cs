using System.Diagnostics;

using Microsoft.UI.Dispatching;
using Microsoft.Windows.ApplicationModel.Resources;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

using ShadowBackup.App.Shell;

using Windows.ApplicationModel.DataTransfer;

namespace ShadowBackup.App;

/// <summary><see cref="IStrings"/> from the app's <c>.resw</c> resources, in the user's language.</summary>
internal sealed class ResourceStrings : IStrings
{
    private readonly ResourceLoader _loader = new();

    public string Text(string key) => _loader.GetString(key);
}

/// <summary>
/// Toasts through Windows App SDK <c>AppNotifications</c>. For this unpackaged app, <see cref="AppNotificationManager.Register()"/>
/// registers an AUMID and a COM activator for the exe under the user's registry hive, so a click reaches a running app
/// (<see cref="AppNotificationManager.NotificationInvoked"/>) or launches it with the toast's arguments.
/// </summary>
internal sealed class AppNotifications : INotifications, IDisposable
{
    /// <summary>The toast argument that carries <see cref="Toast.Activation"/>.</summary>
    public const string ActivationArgument = "activation";

    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();

    public AppNotifications()
    {
        // The handler must be in place before Register, or a click that launched the app is lost.
        AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
        AppNotificationManager.Default.Register();
    }

    public event EventHandler<ToastActivatedEventArgs>? Activated;

    public void Show(Toast toast)
    {
        ArgumentNullException.ThrowIfNull(toast);
        var notification = new AppNotificationBuilder()
            .AddArgument(ActivationArgument, toast.Activation)
            .AddText(toast.Title)
            .AddText(toast.Body)
            .BuildNotification();
        AppNotificationManager.Default.Show(notification);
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
        if (ActivationOf(args) is { } activation)
        {
            _dispatcher.TryEnqueue(() => Activated?.Invoke(this, new ToastActivatedEventArgs(activation)));
        }
    }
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

/// <summary>
/// File and folder pickers owned by the main window (Windows App SDK <c>Microsoft.Windows.Storage.Pickers</c>, which
/// work unpackaged given the window's ID).
/// </summary>
internal sealed class WindowPickers(Func<Microsoft.UI.WindowId> window, IStrings strings) : IPickers
{
    public async Task<string?> PickFolderAsync()
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(window());
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    public async Task<string?> PickFileAsync()
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window());
        picker.FileTypeFilter.Add("*");
        return (await picker.PickSingleFileAsync())?.Path;
    }

    public async Task<string?> PickSaveFileAsync(string suggestedFileName)
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(window())
        {
            SuggestedFileName = Path.GetFileNameWithoutExtension(suggestedFileName),
        };
        var extension = Path.GetExtension(suggestedFileName);
        if (extension.Length > 1)
        {
            picker.FileTypeChoices.Add(strings.Format("Pickers_FilesOfType", extension[1..].ToUpperInvariant()), [extension]);
        }

        return (await picker.PickSaveFileAsync())?.Path;
    }
}

/// <summary>Opens files with their associated app through the shell.</summary>
internal sealed class ShellLauncher : ILauncher
{
    public void OpenWithDefaultApp(string path)
    {
        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }
}
