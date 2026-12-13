using System.ComponentModel;
using System.Globalization;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// The tray app's icon and menu (<see cref="ITrayShell"/>): the icon's badge shows the overall status (protected, running,
/// paused, needs attention or failed); the menu's header says that status and the last backup's outcome, or until when
/// "Pause all" lasts, and its items open the window, back up all of the user's plans now, pause all of them for an hour or
/// until tomorrow (or resume them while paused), and exit. "Pause all" is remembered in the
/// app's settings, so the plans resume on time even when the app restarted meanwhile (and at its next start when it was
/// not running then). Its text follows a language switch at once.
/// </summary>
/// <remarks>Only the tray app has one: an elevated instance runs window-only.</remarks>
public sealed class TrayViewModel : IDisposable
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly ITrayShell _tray;
    private readonly HomeViewModel _home;
    private readonly IAppSettingsStore _settings;
    private readonly TimeProvider _time;
    private readonly ILanguageSwitch _language;
    private readonly SynchronizationContext? _ui;
    private ITimer? _resumeTimer;
    private string? _shown;
    private Task _pausing = Task.CompletedTask;

    public TrayViewModel(ServiceSession session, IStrings strings, ITrayShell tray, HomeViewModel home, IAppSettingsStore settings, TimeProvider time, ILanguageSwitch language)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(tray);
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(language);
        _session = session;
        _strings = strings;
        _tray = tray;
        _home = home;
        _settings = settings;
        _time = time;
        _language = language;
        _ui = SynchronizationContext.Current;
        _session.Live.Changed += OnLiveChanged;
        _session.PropertyChanged += OnChanged;
        _home.PropertyChanged += OnChanged;
        _language.Switched += OnLanguageSwitched;
        ScheduleResume();
        Refresh();
    }

    /// <summary>The user chose "Open": the window should show (and come to the front).</summary>
    public event EventHandler? OpenRequested;

    /// <summary>The user chose "Exit": the app should end (the service and its schedules go on).</summary>
    public event EventHandler? ExitRequested;

    /// <summary>Why the last menu action did not fully happen, as the service said; empty otherwise.</summary>
    public string ErrorMessage { get; private set; } = string.Empty;

    public void Dispose()
    {
        _session.Live.Changed -= OnLiveChanged;
        _session.PropertyChanged -= OnChanged;
        _home.PropertyChanged -= OnChanged;
        _language.Switched -= OnLanguageSwitched;
        _resumeTimer?.Dispose();
    }

    /// <summary>Starts a backup of each of the user's plans now, and returns once they started.</summary>
    public async Task BackUpNowAsync()
    {
        ErrorMessage = string.Empty;
        var plans = MyPlans().Select(plan => plan.Id).ToList();
        var client = new Plans.PlansClient(_session.Channel);
        await Task.WhenAll(plans.Select(async plan =>
        {
            try
            {
                // The run belongs to the service: once it started, this call may go.
                using var call = client.Run(new RunPlanRequest { Plan = plan });
                await call.ResponseStream.MoveNext(CancellationToken.None).ConfigureAwait(true);
            }
            catch (RpcException ex)
            {
                ErrorMessage = ServiceText.Of(_strings, ex);
            }
        })).ConfigureAwait(true);
    }

    /// <summary>Pauses all of the user's plans for <paramref name="duration"/>.</summary>
    public Task PauseAllForAsync(TimeSpan duration) => PauseAllUntilAsync(_time.GetUtcNow() + duration);

    /// <summary>Pauses all of the user's plans until the start of tomorrow, in the user's time zone.</summary>
    public Task PauseAllUntilTomorrowAsync()
    {
        var zone = _time.LocalTimeZone;
        var tomorrow = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).Date.AddDays(1);
        return PauseAllUntilAsync(new DateTimeOffset(tomorrow, zone.GetUtcOffset(tomorrow)));
    }

    /// <summary>
    /// Pauses all of the user's plans that are not paused already, until <paramref name="until"/>. Plans the user had
    /// paused themselves stay out of it, so resuming leaves them paused.
    /// </summary>
    public async Task PauseAllUntilAsync(DateTimeOffset until)
    {
        await _pausing.ConfigureAwait(true);
        var pausing = PauseAsync(until);
        _pausing = pausing;
        await pausing.ConfigureAwait(true);
    }

    /// <summary>Resumes the plans "Pause all" paused.</summary>
    public async Task ResumeAllAsync()
    {
        await _pausing.ConfigureAwait(true);
        var resuming = ResumeAsync();
        _pausing = resuming;
        await resuming.ConfigureAwait(true);
    }

    private async Task PauseAsync(DateTimeOffset until)
    {
        ErrorMessage = string.Empty;
        var paused = new List<string>(_settings.Load().PausedAll?.PlanIds ?? []);
        var client = new Plans.PlansClient(_session.Channel);
        foreach (var plan in MyPlans().Where(plan => !plan.Paused && !paused.Contains(plan.Id, StringComparer.Ordinal)))
        {
            try
            {
                await client.PauseAsync(new PausePlanRequest { Plan = plan.Id });
                paused.Add(plan.Id);
            }
            catch (RpcException ex)
            {
                ErrorMessage = ServiceText.Of(_strings, ex);
            }
        }

        _settings.Save(_settings.Load() with { PausedAll = new PauseAll(paused, until) });
        ScheduleResume();
        Refresh();
    }

    private async Task ResumeAsync()
    {
        ErrorMessage = string.Empty;
        if (_settings.Load().PausedAll is not { } pausedAll)
        {
            return;
        }

        var client = new Plans.PlansClient(_session.Channel);
        foreach (var plan in pausedAll.PlanIds)
        {
            try
            {
                await client.ResumeAsync(new ResumePlanRequest { Plan = plan });
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
            {
                // Deleted meanwhile: nothing to resume.
            }
            catch (RpcException ex)
            {
                // The service is not reached: keep "pause all" so the next start or connection tries again.
                ErrorMessage = ServiceText.Of(_strings, ex);
                return;
            }
        }

        _settings.Save(_settings.Load() with { PausedAll = null });
        ScheduleResume();
        Refresh();
    }

    /// <summary>Sets the timer that resumes the paused plans when their pause ends.</summary>
    private void ScheduleResume()
    {
        _resumeTimer?.Dispose();
        _resumeTimer = null;
        if (_settings.Load().PausedAll is { } pausedAll)
        {
            var due = pausedAll.Until - _time.GetUtcNow();
            _resumeTimer = _time.CreateTimer(_ => OnUi(ResumeIfDue), null, due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private void ResumeIfDue()
    {
        if (_settings.Load().PausedAll is { } pausedAll && _time.GetUtcNow() >= pausedAll.Until && _session.Live.IsCurrent)
        {
            _ = ResumeAllAsync();
        }
    }

    private void OnUi(Action action)
    {
        if (_ui is null)
        {
            action();
        }
        else
        {
            _ui.Post(_ => action(), null);
        }
    }

    private void OnLiveChanged(object? sender, ServiceEvent e)
    {
        if (e.EventCase == ServiceEvent.EventOneofCase.InitialState)
        {
            // Connected (again): a pause that ended while the app was not running or not connected ends now.
            ResumeIfDue();
        }

        Refresh();
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void OnLanguageSwitched(object? sender, EventArgs e) => Refresh();

    private List<PlanInfo> MyPlans() => [.. _session.Live.Plans.Values.Where(plan => CurrentUser.Owns(plan.OwnerSid))];

    /// <summary>Shows the tray's state now, unless it shows that already.</summary>
    private void Refresh()
    {
        var state = State();
        var key = string.Join('\n', [state.Status.ToString(), state.RunInProgress.ToString(), state.ToolTip, .. state.Menu.Select(item => $"{item.Text}|{item.Invoke is not null}")]);
        if (key == _shown)
        {
            return;
        }

        _shown = key;
        _tray.Show(state);
    }

    private TrayState State()
    {
        var connected = _session.State == ServiceConnectionState.Connected && _session.Live.IsCurrent;
        var runs = connected ? _home.Runs.ToList() : [];
        var mine = connected ? MyPlans() : [];
        var pausedAll = _settings.Load().PausedAll;
        var status = StatusOf(connected, runs.Count > 0, pausedAll is not null || (mine.Count > 0 && mine.All(plan => plan.Paused)), mine);
        var text = runs switch
        {
            _ when !connected => ConnectionText.Title(_strings, _session.State),
            [var only] => only.Title,
            [_, ..] => _strings.Format("Tray_RunsInProgress", runs.Count.ToString(CultureInfo.CurrentCulture)),
            _ => _home.StatusText,
        };

        // The header: until when "Pause all" lasts, or the status and the last backup. Without the service the app knows
        // neither, so it says only how the connection is and claims nothing about the backups.
        List<TrayMenuItem> menu = (pausedAll, connected) switch
        {
            (not null, _) => [new(_strings.Format("Tray_PausedUntil", When(pausedAll.Until)), null), new(_strings.Text("Tray_PausedDetail"), null)],
            (null, true) => [new(StatusTitle(status), null), new(LastStatus(mine), null)],
            _ => [new(ConnectionText.Title(_strings, _session.State), null)],
        };
        menu.Add(TrayMenuItem.Separator);
        menu.Add(new TrayMenuItem(_strings.Text("Tray_Open"), () =>
        {
            OpenRequested?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }));
        menu.Add(TrayMenuItem.Separator);
        menu.Add(new TrayMenuItem(_strings.Text("Tray_BackUpNow"), mine.Count > 0 ? BackUpNowAsync : null));
        if (pausedAll is not null)
        {
            menu.Add(new TrayMenuItem(_strings.Text("Tray_ResumeAll"), connected ? ResumeAllAsync : null));
        }
        else
        {
            menu.Add(new TrayMenuItem(_strings.Text("Tray_PauseForAnHour"), mine.Count > 0 ? () => PauseAllForAsync(TimeSpan.FromHours(1)) : null));
            menu.Add(new TrayMenuItem(_strings.Text("Tray_PauseUntilTomorrow"), mine.Count > 0 ? PauseAllUntilTomorrowAsync : null));
        }

        menu.Add(TrayMenuItem.Separator);
        menu.Add(new TrayMenuItem(_strings.Text("Tray_Exit"), () =>
        {
            ExitRequested?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }));
        return new TrayState(status, runs.Count > 0, _strings.Format("Tray_ToolTip", text), menu);
    }

    /// <summary>
    /// The badge: failed when the service is not reached; else a run in progress, then a pause, then a failed last backup,
    /// then what Home says (protected, or something that needs attention).
    /// </summary>
    private TrayStatus StatusOf(bool connected, bool running, bool paused, List<PlanInfo> mine) => connected switch
    {
        false when _session.State == ServiceConnectionState.Connecting => TrayStatus.Connecting,
        false => TrayStatus.Failed,
        _ when running => TrayStatus.Running,
        _ when paused => TrayStatus.Paused,
        _ when mine.Any(plan => plan.LastRun is { Status: RunStatus.Failed }) => TrayStatus.Failed,
        _ when _home.Status == ProtectionStatus.Protected => TrayStatus.Protected,
        _ => TrayStatus.NeedsAttention,
    };

    /// <summary>The menu header's title for <paramref name="status"/> ("Backups are up to date").</summary>
    private string StatusTitle(TrayStatus status) => _strings.Text($"Tray_Status_{status}");

    /// <summary>The latest ended backup of the user's plans: which plan, how it ended, and when.</summary>
    private string LastStatus(List<PlanInfo> plans)
    {
        var last = plans
            .Where(plan => plan.LastRun is { EndedAt: not null })
            .Select(plan => plan.LastRun)
            .MaxBy(run => run.EndedAt.ToDateTimeOffset());
        return last is null
            ? _strings.Text("Tray_LastBackup_Never")
            : _strings.Format("Tray_LastBackup", last.PlanName, RunText.Outcome(_strings, last.Status), TimeText.Local(last.EndedAt, _time.LocalTimeZone));
    }

    /// <summary>A time in the user's zone: the time alone today, else the date and time.</summary>
    private string When(DateTimeOffset at)
    {
        var zone = _time.LocalTimeZone;
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var today = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).Date;
        return local.Date == today ? TimeText.TimeOfDay(local) : TimeText.DateTime(local);
    }
}
