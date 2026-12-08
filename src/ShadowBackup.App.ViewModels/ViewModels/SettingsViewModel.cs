using System.ComponentModel;
using System.Globalization;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// Settings: the service's version and status, whether the service treats this user as an administrator, the app's
/// language, which toasts the user wants, starting at sign-in, a test toast that proves a click on a notification
/// reaches the app, Updates (<see cref="UpdatesViewModel"/>), and About: the app's version, its license and the
/// third-party notices.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly INotifications _notifications;
    private readonly IAppSettingsStore _settings;
    private readonly ISignInStore _signIn;
    private readonly ILanguageSwitch _language;
    private readonly AppAbout _about;
    private readonly ILauncher _launcher;
    private bool _loading;

    public SettingsViewModel(
        ServiceSession session,
        IStrings strings,
        INotifications notifications,
        IAppSettingsStore settings,
        ISignInStore signIn,
        ILanguageSwitch language,
        AppAbout about,
        ILauncher launcher,
        IConfirmations confirmations,
        IInstallerLauncher installer)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(signIn);
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(about);
        ArgumentNullException.ThrowIfNull(launcher);
        _session = session;
        _strings = strings;
        _notifications = notifications;
        _settings = settings;
        _signIn = signIn;
        _language = language;
        _about = about;
        _launcher = launcher;
        AboutVersion = strings.Format("Settings_About_Version", about.Version);
        AboutLicense = strings.Text("Settings_About_License");
        Updates = new UpdatesViewModel(session, strings, confirmations, installer);
        _session.PropertyChanged += OnSessionChanged;
        LanguageChoices =
        [
            new Choice<string?>(null, strings.Text("Settings_Language_System")),
            new Choice<string?>(AppLanguage.English, strings.Text("Settings_Language_English")),
            new Choice<string?>(AppLanguage.Turkish, strings.Text("Settings_Language_Turkish")),
        ];
        var saved = AppLanguage.Supported(settings.Load().Language);
        SelectedLanguage = LanguageChoices.Single(choice => choice.Value == saved);
        SetUpSignInEntry();
        Refresh();
        LoadPreferences();
    }

    /// <summary>Stops following the session: the window that showed this ViewModel was replaced (a language switch) or closed.</summary>
    public void Dispose()
    {
        _session.PropertyChanged -= OnSessionChanged;
        Updates.Dispose();
    }

    /// <summary>The Updates section.</summary>
    public UpdatesViewModel Updates { get; }

    /// <summary>The languages the app can show: Windows' own (the default), English and Turkish.</summary>
    public IReadOnlyList<Choice<string?>> LanguageChoices { get; }

    /// <summary>
    /// The language the user chose. A new choice applies at once (<see cref="ILanguageSwitch"/>) and is kept for the
    /// app's next start (<see cref="AppLanguage"/>).
    /// </summary>
    [ObservableProperty]
    public partial Choice<string?> SelectedLanguage { get; set; }

    partial void OnSelectedLanguageChanged(Choice<string?> value)
    {
        var language = value?.Value;
        var saved = _settings.Load().Language;
        if (saved == language)
        {
            return;
        }

        _settings.Save(_settings.Load() with { Language = language });
        if (AppLanguage.Supported(saved) != language)
        {
            _language.Switch(language);
        }
    }

    /// <summary>Toasts when a run fails, completes with warnings or is interrupted.</summary>
    [ObservableProperty]
    public partial bool NotifyRunProblems { get; set; }

    /// <summary>Toasts when a run succeeds (routine; off by default).</summary>
    [ObservableProperty]
    public partial bool NotifyRunSucceeded { get; set; }

    /// <summary>Reminders when a plan has gone <see cref="StaleProtectionDays"/> days without a successful backup.</summary>
    [ObservableProperty]
    public partial bool NotifyStaleProtection { get; set; }

    /// <summary>After how many days without a successful backup a plan is reminded of (at least 1; a number box's value).</summary>
    [ObservableProperty]
    public partial double StaleProtectionDays { get; set; }

    /// <summary>Toasts when a backup starts because its drive was connected, and when the drive is safe to unplug.</summary>
    [ObservableProperty]
    public partial bool NotifyDriveBackups { get; set; }

    /// <summary>
    /// Whether the app starts in the tray when the user signs in to Windows: installed, the machine-wide entry as this
    /// user approved it; a development build, the user's own Run value.
    /// </summary>
    [ObservableProperty]
    public partial bool StartAtSignIn { get; set; }

    partial void OnNotifyRunProblemsChanged(bool value) => SavePreferences();

    partial void OnNotifyRunSucceededChanged(bool value) => SavePreferences();

    partial void OnNotifyStaleProtectionChanged(bool value) => SavePreferences();

    partial void OnStaleProtectionDaysChanged(double value) => SavePreferences();

    partial void OnNotifyDriveBackupsChanged(bool value) => SavePreferences();

    partial void OnNotifyUpdateAvailableChanged(bool value) => SavePreferences();

    /// <summary>Toasts when a newer version of Shadow Backup is available (one per version).</summary>
    [ObservableProperty]
    public partial bool NotifyUpdateAvailable { get; set; }

    partial void OnStartAtSignInChanged(bool value)
    {
        if (_loading)
        {
            return;
        }

        _signIn.StartsAtSignIn = value;
    }

    /// <summary>
    /// Installed, the MSI's machine-wide entry starts the app, so a Run value of the user's own (a development install's)
    /// is stale: it would start the app twice. A development build adds the user's Run value on its first run (only once,
    /// so "off" stays off).
    /// </summary>
    private void SetUpSignInEntry()
    {
        if (_signIn.RunsInstalled)
        {
            if (_signIn.UserRunEntry)
            {
                _signIn.UserRunEntry = false;
            }

            return;
        }

        var settings = _settings.Load();
        if (!settings.SignInEntryAdded)
        {
            _signIn.UserRunEntry = true;
            _settings.Save(settings with { SignInEntryAdded = true });
        }
    }

    /// <summary>"Version X.Y.Z": the version of this app.</summary>
    public string AboutVersion { get; }

    /// <summary>The app's license, by name.</summary>
    public string AboutLicense { get; }

    /// <summary>Whether third-party notices are installed beside the app (a development build has none).</summary>
    public bool HasNotices => _about.NoticesPath is not null;

    /// <summary>Opens the license with the app Windows associates with text files.</summary>
    [RelayCommand]
    private void OpenLicense() => _launcher.OpenWithDefaultApp(_about.LicensePath);

    /// <summary>Opens the third-party notices with the app Windows associates with text files.</summary>
    [RelayCommand(CanExecute = nameof(HasNotices))]
    private void OpenNotices() => _launcher.OpenWithDefaultApp(_about.NoticesPath!);

    private void LoadPreferences()
    {
        _loading = true;
        try
        {
            var preferences = _settings.Load().Notifications;
            NotifyRunProblems = preferences.RunProblems;
            NotifyRunSucceeded = preferences.RunSucceeded;
            NotifyStaleProtection = preferences.StaleProtection;
            StaleProtectionDays = preferences.StaleProtectionDays;
            NotifyDriveBackups = preferences.DriveBackups;
            NotifyUpdateAvailable = preferences.UpdateAvailable;
            StartAtSignIn = _signIn.StartsAtSignIn;
        }
        finally
        {
            _loading = false;
        }
    }

    private void SavePreferences()
    {
        if (_loading)
        {
            return;
        }

        _settings.Save(_settings.Load() with
        {
            Notifications = new NotificationPreferences
            {
                RunProblems = NotifyRunProblems,
                RunSucceeded = NotifyRunSucceeded,
                StaleProtection = NotifyStaleProtection,
                StaleProtectionDays = double.IsNaN(StaleProtectionDays) ? new NotificationPreferences().StaleProtectionDays : (int)Math.Clamp(StaleProtectionDays, 1, 365),
                DriveBackups = NotifyDriveBackups,
                UpdateAvailable = NotifyUpdateAvailable,
            },
        });
    }

    /// <summary>The service's product version, or "Unknown" while it is not reached.</summary>
    [ObservableProperty]
    public partial string ServiceVersion { get; private set; } = string.Empty;

    /// <summary>The connection's state, in words.</summary>
    [ObservableProperty]
    public partial string ServiceStatus { get; private set; } = string.Empty;

    /// <summary>What to do about the connection's state; empty when connected.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServiceGuidance))]
    public partial string ServiceGuidance { get; private set; } = string.Empty;

    /// <summary>Whether there is guidance to show (its row takes no room otherwise).</summary>
    public bool HasServiceGuidance => ServiceGuidance.Length > 0;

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
