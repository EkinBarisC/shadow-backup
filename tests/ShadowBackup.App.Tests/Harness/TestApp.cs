using Microsoft.Extensions.Logging.Abstractions;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>
/// The app as the ViewModel tests see it: the real <see cref="ServiceSession"/> talking to a real service through the
/// real pipe, the real ViewModels built on a test <see cref="UiThread"/>, the app's real English resources, and fakes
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

    /// <summary>Plans: the list, the create/edit form and the plan actions.</summary>
    public PlansViewModel Plans { get; private set; } = null!;

    /// <summary>The folder and file pickers the user answers through.</summary>
    public ScriptedPickers Pickers { get; } = new();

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

    /// <summary>The "save as" picker the user answers through.</summary>
    public ScriptedSaveFilePicker SaveFilePicker { get; } = new();

    /// <summary>The Restore screen (timeline, browser, restore), on a clock in a fixed time zone (<see cref="ZonedClock.Istanbul"/>).</summary>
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
    public RecordingLauncher Launcher { get; } = new();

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
    public static Task<TestApp> StartAsync(ServiceTestHost service, Func<ServiceSessionOptions, ServiceSessionOptions>? configure = null)
    {
        var options = OptionsFor(service.PipeName);
        return StartAsync(configure is null ? options : configure(options));
    }

    /// <summary>The app with a session started from <paramref name="options"/>.</summary>
    public static async Task<TestApp> StartAsync(ServiceSessionOptions options)
    {
        var ui = new UiThread();
        try
        {
            var notifications = new RecordingNotifications();
            var clipboard = new RecordingClipboard();
            return await ui.InvokeAsync(() =>
            {
                var session = new ServiceSession(options, TimeProvider.System, NullLogger<ServiceSession>.Instance);
                var strings = new ReswStrings();
                var shell = new ShellViewModel(session, strings, notifications, new SettingsViewModel(session, strings, notifications));
                var home = new HomeViewModel(session, strings, TimeProvider.System);
                session.Start();
                var app = new TestApp(ui, session, notifications, shell, home) { Clipboard = clipboard };
                app.Setup = new SetupWizardViewModel(session, strings, app.Pickers, clipboard, app.SaveFilePicker, app.Printer, app.Volumes, app.KnownFolders);
                app.Diagnostics = new DiagnosticsViewModel(
                    session, strings, app.SaveFilePicker, new AppLogs(app.AppLogsDirectory), TimeProvider.System, NullLogger<DiagnosticsViewModel>.Instance);
                app.Activity = new ActivityViewModel(session, strings, clipboard, app.SaveFilePicker);
                app.Restore = new RestoreViewModel(session, strings, app.Pickers, app.Launcher, ZonedClock.Istanbul);
                app.Plans = new PlansViewModel(session, strings, app.Pickers);
                app.Repositories = new RepositoriesViewModel(session, strings, app.Pickers, clipboard, app.SaveFilePicker, app.Printer, app.Elevation);
                return app;
            });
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
        await Session.DisposeAsync();
        Ui.Dispose();
        _appLogs.Dispose();
    }
}
