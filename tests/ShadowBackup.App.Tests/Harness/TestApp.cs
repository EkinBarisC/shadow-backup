using Microsoft.Extensions.Logging.Abstractions;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>
/// The app as the ViewModel tests see it: the real <see cref="ServiceSession"/> talking to a real service through the
/// real pipe, the real ViewModels built on a test <see cref="UiThread"/>, the app's real resources (English unless a test asks for Turkish), and fakes
/// only at the shell edge (<see cref="RecordingNotifications"/>). Read ViewModel state through <see cref="OnUi{T}"/>
/// and wait for it with <see cref="UntilAsync"/>, as the UI would.
/// </summary>
internal sealed class TestApp : IAsyncDisposable
{
    /// <summary>How long <see cref="UntilAsync"/> waits before failing the test.</summary>
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    private readonly TempDirectory _appLogs = new();

    private TestApp(UiThread ui, ServiceSession session, RecordingNotifications notifications, ShellViewModel shell, HomeViewModel home)
    {
        Ui = ui;
        Session = session;
        Notifications = notifications;
        Shell = shell;
        Home = home;
    }

    public RecordingClipboard Clipboard { get; private init; } = new();

    /// <summary>The language the app shows (its resources), and the switches the app asked for.</summary>
    public TestLanguage Language { get; private init; } = null!;

    /// <summary>Plans: the list, the create/edit form and the plan actions.</summary>
    public PlansViewModel Plans { get; private set; } = null!;

    /// <summary>The folder, file and "save as" pickers the user answers through.</summary>
    public ScriptedPickers Pickers { get; private init; } = new();

    /// <summary>The confirmation dialogs the user answers (yes, unless a test says otherwise).</summary>
    public ScriptedConfirmations Confirmations { get; private init; } = new();

    /// <summary>The elevated msiexec runs "Update now" asked for (and whether the user approves the UAC prompt).</summary>
    public RecordingInstallerLauncher InstallerLauncher { get; private init; } = new();

    /// <summary>Activity: run history and run details.</summary>
    public ActivityViewModel Activity { get; private set; } = null!;

    public UiThread Ui { get; }

    public ServiceSession Session { get; }

    public RecordingNotifications Notifications { get; }

    public ShellViewModel Shell { get; }

    public SettingsViewModel Settings => Shell.Settings;

    public HomeViewModel Home { get; }
    /// <summary>Settings' diagnostics bundle.</summary>
    public DiagnosticsViewModel Diagnostics { get; private set; } = null!;

    /// <summary>The app's settings (notification preferences, "pause all"), in memory.</summary>
    public MemorySettingsStore SettingsStore { get; private init; } = new();

    /// <summary>The sign-in entries that start the app in the tray at sign-in (installed or development).</summary>
    public MemorySignInStore SignIn { get; private init; } = new();

    /// <summary>What Settings &gt; About shows and opens: the running version, the license and the third-party notices.</summary>
    public static AppAbout About { get; } = new("1.2.3", @"C:\Program Files\Shadow Backup\App\LICENSE.txt", @"C:\Program Files\Shadow Backup\App\THIRD-PARTY-NOTICES.txt");

    /// <summary>The tray icon and menu the tray shows (the shell edge).</summary>
    public RecordingTray TrayIcon { get; private init; } = new();

    /// <summary>The tray: icon state, menu, pause all.</summary>
    public TrayViewModel Tray { get; private init; } = null!;

    /// <summary>The tray's toasts.</summary>
    public ToastNotifier Toasts { get; private init; } = null!;

    /// <summary>The tray's idle reports; <see langword="null"/> unless the test gave the session's input.</summary>
    public IdleReporter? IdleReporter { get; private init; }

    /// <summary>
    /// The Restore screen (timeline, browser, restore), on a clock in a fixed time zone (<see cref="ZonedClock.Istanbul"/>)
    /// unless the test gave it its own.
    /// </summary>
    public RestoreViewModel Restore { get; private set; } = null!;

    /// <summary>Repositories: the list, add, key actions, verify and the administrator-only actions.</summary>
    public RepositoriesViewModel Repositories { get; private set; } = null!;

    /// <summary>What the app printed (a recovery key).</summary>
    public RecordingPrinter Printer { get; } = new();

    /// <summary>"Restart as administrator", counted.</summary>
    public RecordingElevation Elevation { get; } = new();

    /// <summary>The setup wizard: destination, password, recovery key, sources, schedule, first backup.</summary>
    public SetupWizardViewModel Setup { get; private set; } = null!;

    /// <summary>The drives the setup wizard sees connected.</summary>
    public ScriptedVolumes Volumes { get; } = new();

    /// <summary>The user's known folders, as the setup wizard sees them.</summary>
    public ScriptedKnownFolders KnownFolders { get; } = new();

    /// <summary>What the app opened with the default app (a restored folder, a file).</summary>
    public RecordingLauncher Launcher { get; private init; } = new();

    /// <summary>The app's own log folder (a temp folder; <c>%LocalAppData%\ShadowBackup\logs</c> in the app).</summary>
    public string AppLogsDirectory => _appLogs.Path;

    /// <summary>
    /// Session options for <paramref name="pipeName"/> with short timings, so losing and finding the service takes
    /// milliseconds, and the service control manager reporting the service as running.
    /// </summary>
    public static ServiceSessionOptions OptionsFor(string pipeName) => new()
    {
        PipeName = pipeName,
        ServiceAccount = ServiceTestHost.ServiceAccount,
        ClientVersion = "test",
        ConnectTimeout = TimeSpan.FromMilliseconds(500),
        InitialRetryDelay = TimeSpan.FromMilliseconds(50),
        MaxRetryDelay = TimeSpan.FromMilliseconds(500),
        QueryInstalledService = () => InstalledServiceState.Running,
    };

    /// <summary>The app connected to <paramref name="service"/>; <paramref name="configure"/> adjusts the session's options.</summary>
    public static Task<TestApp> StartAsync(
        ServiceTestHost service,
        Func<ServiceSessionOptions, ServiceSessionOptions>? configure = null,
        TimeProvider? clock = null,
        MemorySettingsStore? settings = null,
        FakeSessionInput? input = null,
        string language = AppLanguage.English,
        MemorySignInStore? signIn = null,
        TimeProvider? restoreClock = null,
        TimeProvider? liveClock = null)
    {
        var options = OptionsFor(service.PipeName);
        return StartAsync(configure is null ? options : configure(options), clock, settings, input, language, signIn, restoreClock, liveClock);
    }

    /// <summary>
    /// The app with a session started from <paramref name="options"/>; the tray and its toasts run on
    /// <paramref name="clock"/> (the system clock when <see langword="null"/>), with the app's <paramref name="settings"/> (new ones when <see langword="null"/>).
    /// With the session's <paramref name="input"/> the tray also sends idle reports, on <paramref name="clock"/>; without, it sends none.
    /// The app runs in <paramref name="language"/>: its resources, and the UI thread's culture for formatting and sorting.
    /// The Restore screen runs on <paramref name="restoreClock"/> (the system clock in Istanbul when <see langword="null"/>).
    /// The session's live state times runs' progress (time left) on <paramref name="liveClock"/> (the system clock when <see langword="null"/>).
    /// </summary>
    public static async Task<TestApp> StartAsync(
        ServiceSessionOptions options,
        TimeProvider? clock = null,
        MemorySettingsStore? settings = null,
        FakeSessionInput? input = null,
        string language = AppLanguage.English,
        MemorySignInStore? signIn = null,
        TimeProvider? restoreClock = null,
        TimeProvider? liveClock = null)
    {
        var ui = new UiThread(System.Globalization.CultureInfo.GetCultureInfo(language));
        try
        {
            var notifications = new RecordingNotifications();
            var clipboard = new RecordingClipboard();
            var settingsStore = settings ?? new MemorySettingsStore();
            var signInStore = signIn ?? new MemorySignInStore();
            var launcher = new RecordingLauncher();
            var confirmations = new ScriptedConfirmations();
            var installer = new RecordingInstallerLauncher();
            var appClock = clock ?? TimeProvider.System;
            var started = await ui.InvokeAsync(() =>
            {
                var session = new ServiceSession(options, TimeProvider.System, NullLogger<ServiceSession>.Instance, liveClock);
                var strings = new TestLanguage(language);
                var pickers = new ScriptedPickers();
                var activity = new ActivityViewModel(session, strings, clipboard, pickers);
                var shell = new ShellViewModel(session, strings, notifications, new SettingsViewModel(session, strings, notifications, settingsStore, signInStore, strings, About, launcher, confirmations, installer), activity);
                var home = new HomeViewModel(session, strings, appClock, strings);
                var toasts = new ToastNotifier(session, strings, notifications, settingsStore, appClock);
                var trayIcon = new RecordingTray();
                var tray = new TrayViewModel(session, strings, trayIcon, home, settingsStore, appClock, strings);
                var idleReporter = input is null ? null : new IdleReporter(session, input, appClock);
                session.Start();
                var app = new TestApp(ui, session, notifications, shell, home)
                {
                    Clipboard = clipboard,
                    Pickers = pickers,
                    SettingsStore = settingsStore,
                    SignIn = signInStore,
                    Launcher = launcher,
                    Confirmations = confirmations,
                    InstallerLauncher = installer,
                    Toasts = toasts,
                    TrayIcon = trayIcon,
                    Tray = tray,
                    IdleReporter = idleReporter,
                    Language = strings,
                };
                app.Setup = new SetupWizardViewModel(session, strings, app.Pickers, clipboard, app.Printer, app.Volumes, app.KnownFolders);
                app.Diagnostics = new DiagnosticsViewModel(
                    session, strings, app.Pickers, new AppLogs(app.AppLogsDirectory), TimeProvider.System, NullLogger<DiagnosticsViewModel>.Instance);
                app.Activity = activity;
                app.Restore = new RestoreViewModel(session, strings, app.Pickers, app.Launcher, restoreClock ?? ZonedClock.Istanbul);
                app.Plans = new PlansViewModel(session, strings, app.Pickers, app.Confirmations, app.KnownFolders);
                app.Repositories = new RepositoriesViewModel(session, strings, app.Pickers, clipboard, app.Printer, app.Elevation, app.Confirmations, app.Volumes, appClock);
                return app;
            });

            // Building every ViewModel at once (and JIT-compiling them, slow on a loaded machine) is the app starting,
            // not the UI thread blocked by what a test does: measure from here.
            ui.ResetLongestWorkItem();
            return started;
        }
        catch
        {
            ui.Dispose();
            throw;
        }
    }

    /// <summary>Reads ViewModel state on the UI thread.</summary>
    public Task<T> OnUi<T>(Func<T> read) => Ui.InvokeAsync(read);

    /// <summary>Runs <paramref name="action"/> on the UI thread (a click, a navigation).</summary>
    public Task OnUi(Action action) => Ui.InvokeAsync(action);

    /// <summary>Runs <paramref name="action"/> on the UI thread and waits until it completes (an async command).</summary>
    public Task OnUi(Func<Task> action) => Ui.InvokeAsync(action);

    /// <summary>Runs <paramref name="function"/> on the UI thread and waits for its result.</summary>
    public Task<T> OnUi<T>(Func<Task<T>> function) => Ui.InvokeAsync(function);

    /// <summary>Waits until <paramref name="condition"/>, checked on the UI thread, holds.</summary>
    public async Task UntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (!await Ui.InvokeAsync(condition))
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Timed out after {WaitLimit.TotalSeconds:0} s waiting until {because}. Session state: {Session.State}.");
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Waits until the session is in <paramref name="state"/>.</summary>
    public Task UntilStateAsync(ServiceConnectionState state) => UntilAsync(() => Session.State == state, $"the session is {state}");

    public async ValueTask DisposeAsync()
    {
        await Ui.InvokeAsync(() =>
        {
            foreach (IDisposable window in new IDisposable[] { Shell, Settings, Plans, Repositories, Restore, Activity, Setup })
            {
                window.Dispose();
            }
        });
        await Ui.InvokeAsync(Toasts.Dispose);
        await Ui.InvokeAsync(Tray.Dispose);
        await Ui.InvokeAsync(Home.Dispose);
        if (IdleReporter is { } idleReporter)
        {
            await Ui.InvokeAsync(idleReporter.Dispose);
        }

        await Session.DisposeAsync();
        Ui.Dispose();
        _appLogs.Dispose();
    }
}
