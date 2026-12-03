using System.ComponentModel;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// Settings: the service's version and status, whether the service treats this user as an administrator, and a test
/// toast that proves a click on a notification reaches the app.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly INotifications _notifications;

    public SettingsViewModel(ServiceSession session, IStrings strings, INotifications notifications)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _strings = strings;
        _notifications = notifications;
        _session.PropertyChanged += OnSessionChanged;
        Refresh();
    }

    /// <summary>The service's product version, or "Unknown" while it is not reached.</summary>
    [ObservableProperty]
    public partial string ServiceVersion { get; private set; } = string.Empty;

    /// <summary>The connection's state, in words.</summary>
    [ObservableProperty]
    public partial string ServiceStatus { get; private set; } = string.Empty;

    /// <summary>What to do about the connection's state; empty when connected.</summary>
    [ObservableProperty]
    public partial string ServiceGuidance { get; private set; } = string.Empty;

    /// <summary>How many of this user's runs (all runs, for an administrator) are in progress, in words.</summary>
    [ObservableProperty]
    public partial string ActivitySummary { get; private set; } = string.Empty;

    /// <summary>Whether the service treats this user as an administrator; <see langword="null"/> while it is not reached.</summary>
    [ObservableProperty]
    public partial bool? IsAdministrator { get; private set; }

    /// <summary><see cref="IsAdministrator"/> in words.</summary>
    [ObservableProperty]
    public partial string Role { get; private set; } = string.Empty;

    /// <summary>What happened to the test notification; empty before one is sent.</summary>
    [ObservableProperty]
    public partial string TestNotificationResult { get; private set; } = string.Empty;

    /// <summary>Shows a test toast; clicking it opens Settings and says that it reached the app.</summary>
    [RelayCommand]
    private void SendTestNotification()
    {
        _notifications.Show(new Toast(
            _strings.Text("TestNotification_Title"),
            _strings.Text("TestNotification_Body"),
            new AppActivation(PageKind.Settings, IsTestNotification: true).ToString()));
        TestNotificationResult = _strings.Text("TestNotification_Sent");
    }

    /// <summary>The user clicked the test toast and the app was activated by it.</summary>
    internal void OnTestNotificationActivated() => TestNotificationResult = _strings.Text("TestNotification_Received");

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        var status = _session.Status;
        ServiceVersion = status?.Version ?? _strings.Text("Settings_Unknown");
        ServiceStatus = ConnectionText.Title(_strings, _session.State);
        ServiceGuidance = ConnectionText.Guidance(_strings, _session.State);
        ActivitySummary = status switch
        {
            null => _strings.Text("Settings_Unknown"),
            { ActiveRuns: 0 } => _strings.Text("Settings_NothingRunning"),
            { ActiveRuns: 1 } => _strings.Text("Settings_OneRunInProgress"),
            _ => _strings.Format("Settings_RunsInProgress", status.ActiveRuns),
        };
        IsAdministrator = status?.CallerIsAdministrator;
        Role = IsAdministrator switch
        {
            true => _strings.Text("Settings_Role_Administrator"),
            false => _strings.Text("Settings_Role_StandardUser"),
            null => _strings.Text("Settings_Unknown"),
        };
    }
}
