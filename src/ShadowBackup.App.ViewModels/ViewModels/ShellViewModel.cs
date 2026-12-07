using System.ComponentModel;

using CommunityToolkit.Mvvm.ComponentModel;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>One entry of the navigation pane.</summary>
public sealed record NavigationItem(PageKind Page, string Title);

/// <summary>
/// The window's shell: the navigation between screens, the connection banner (what is wrong with the connection to the
/// service and what to do about it), and toast activations, which open the screen a toast is about.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly INotifications _notifications;
    private readonly ActivityViewModel? _activity;

    public ShellViewModel(ServiceSession session, IStrings strings, INotifications notifications, SettingsViewModel settings, ActivityViewModel? activity = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(notifications);
        _session = session;
        _strings = strings;
        _notifications = notifications;
        _activity = activity;
        Settings = settings;
        Pages = [.. Enum.GetValues<PageKind>().Select(page => new NavigationItem(page, strings.Text($"Navigation_{page}")))];
        _session.PropertyChanged += OnSessionChanged;
        _notifications.Activated += OnToastActivated;
        Refresh();
    }

    /// <summary>Stops following the session and toast clicks: the window was replaced (a language switch) or closed.</summary>
    public void Dispose()
    {
        _session.PropertyChanged -= OnSessionChanged;
        _notifications.Activated -= OnToastActivated;
    }

    public SettingsViewModel Settings { get; }

    /// <summary>The screens, in navigation order.</summary>
    public IReadOnlyList<NavigationItem> Pages { get; }

    /// <summary>The screen shown.</summary>
    [ObservableProperty]
    public partial PageKind CurrentPage { get; set; } = PageKind.Home;

    /// <summary>Whether the banner shows: the service is not reached (or not yet).</summary>
    [ObservableProperty]
    public partial bool ShowsConnectionBanner { get; private set; }

    /// <summary>Whether the banner reports a problem, rather than the connection being made.</summary>
    [ObservableProperty]
    public partial bool IsConnectionProblem { get; private set; }

    /// <summary>The banner's title.</summary>
    [ObservableProperty]
    public partial string ConnectionTitle { get; private set; } = string.Empty;

    /// <summary>The banner's text: what to do.</summary>
    [ObservableProperty]
    public partial string ConnectionGuidance { get; private set; } = string.Empty;

    /// <summary>
    /// Handles an activation argument (a toast click, or the arguments the app was launched with by one): opens the
    /// screen it names, and a run's details when it names a run. Unknown arguments are ignored.
    /// </summary>
    public void Activate(string? argument)
    {
        if (AppActivation.Parse(argument) is not { } activation)
        {
            return;
        }

        CurrentPage = activation.Page;
        if (activation.IsTestNotification)
        {
            Settings.OnTestNotificationActivated();
        }

        if (activation.RunId is { } runId && _activity is not null)
        {
            _ = _activity.OpenRunAsync(runId);
        }
    }

    private void OnToastActivated(object? sender, ToastActivatedEventArgs e) => Activate(e.Activation);

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        var state = _session.State;
        ShowsConnectionBanner = state != ServiceConnectionState.Connected;
        IsConnectionProblem = state.IsProblem();
        ConnectionTitle = ConnectionText.Title(_strings, state);
        ConnectionGuidance = ConnectionText.Guidance(_strings, state);
    }
}
