using System.Globalization;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// The tray app's toasts, driven by the service's event feed (<see cref="ServiceSession.Live"/>), for the user's own runs
/// and plans: a run that failed, completed with warnings or was interrupted (its button opens the run's details); a plan
/// without a successful backup for a number of days (at most one reminder per plan per local day, checked on the app's
/// clock); a backup that started because its drive was connected, and "safe to unplug" once nothing uses that
/// repository any more; a newer version of Shadow Backup, once per version (its button opens Settings). Routine
/// successes are quiet unless the user asks for them. The user's
/// <see cref="NotificationPreferences"/> are read at each decision, so a change in Settings applies at once.
/// </summary>
/// <remarks>Only the tray app shows toasts: an elevated instance (which cannot) does not create one.</remarks>
public sealed class ToastNotifier : IDisposable
{
    /// <summary>How often stale protection is checked besides on each change of the plans.</summary>
    public static readonly TimeSpan StaleCheckInterval = TimeSpan.FromHours(1);

    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly INotifications _notifications;
    private readonly IAppSettingsStore _settings;
    private readonly TimeProvider _time;
    private readonly SynchronizationContext? _ui;
    private readonly ITimer _staleTimer;

    // Repositories a drive-connect backup used, with the plans whose retention forget is still to come after their
    // backup succeeded (PlanRunner starts it only once the backup ended).
    private readonly Dictionary<string, HashSet<string>> _driveRepositories = new(StringComparer.Ordinal);

    public ToastNotifier(ServiceSession session, IStrings strings, INotifications notifications, IAppSettingsStore settings, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(notifications);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(time);
        _session = session;
        _strings = strings;
        _notifications = notifications;
        _settings = settings;
        _time = time;
        _ui = SynchronizationContext.Current;
        _session.Live.Changed += OnLiveChanged;
        _staleTimer = time.CreateTimer(_ => OnUi(CheckStaleProtection), null, StaleCheckInterval, StaleCheckInterval);
    }

    public void Dispose()
    {
        _session.Live.Changed -= OnLiveChanged;
        _staleTimer.Dispose();
    }

    private NotificationPreferences Preferences => _settings.Load().Notifications;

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
        switch (e.EventCase)
        {
            case ServiceEvent.EventOneofCase.RunStarted:
                OnRunStarted(e.RunStarted);
                break;
            case ServiceEvent.EventOneofCase.RunEnded:
                OnRunEnded(e.RunEnded);
                break;
            case ServiceEvent.EventOneofCase.InitialState:
                CheckStaleProtection();
                CheckUpdate();
                break;
            case ServiceEvent.EventOneofCase.UpdateAvailable:
            case ServiceEvent.EventOneofCase.UpdateStatusChanged:
                CheckUpdate();
                break;
            case ServiceEvent.EventOneofCase.PlanCreated:
            case ServiceEvent.EventOneofCase.PlanChanged:
                CheckStaleProtection();
                break;
            default:
                break;
        }
    }

    private void OnRunStarted(RunInfo run)
    {
        if (!CurrentUser.Owns(run.OwnerSid) || run is not { Kind: RunKind.Backup, Trigger: RunTrigger.DriveConnect })
        {
            return;
        }

        if (!_driveRepositories.ContainsKey(run.RepositoryId))
        {
            _driveRepositories[run.RepositoryId] = new HashSet<string>(StringComparer.Ordinal);
        }

        if (Preferences.DriveBackups)
        {
            _notifications.Show(new Toast(
                _strings.Format("Toast_DriveBackupStarted_Title", run.RepositoryName),
                _strings.Format("Toast_DriveBackupStarted_Body", RunText.Plan(_strings, run)),
                AppActivation.ForRun(run.Id).ToString()));
        }
    }

    private void OnRunEnded(RunInfo run)
    {
        if (!CurrentUser.Owns(run.OwnerSid))
        {
            return;
        }

        ShowOutcome(run);
        OnDriveRunEnded(run);
    }

    /// <summary>A toast for how the run ended, if the user wants one for that outcome.</summary>
    private void ShowOutcome(RunInfo run)
    {
        var preferences = Preferences;
        var subject = Subject(run);
        var toast = run.Status switch
        {
            RunStatus.Failed when preferences.RunProblems => (_strings.Format("Toast_RunFailed_Title", subject), ServiceText.ErrorOf(_strings, run)),
            RunStatus.Interrupted when preferences.RunProblems => (_strings.Format("Toast_RunInterrupted_Title", subject), ServiceText.ErrorOf(_strings, run)),
            RunStatus.CompletedWithWarnings when preferences.RunProblems => (
                _strings.Format("Toast_RunCompletedWithWarnings_Title", subject),
                run.WarningCount == 1 ? _strings.Text("Toast_OneWarning_Body") : _strings.Format("Toast_Warnings_Body", run.WarningCount)),
            RunStatus.Succeeded when preferences.RunSucceeded && run.Trigger != RunTrigger.Retention => (
                _strings.Format("Toast_RunSucceeded_Title", subject), RunText.Summary(_strings, run)),
            _ => default((string Title, string Body)?),
        };
        if (toast is not { } shown)
        {
            return;
        }

        var activation = AppActivation.ForRun(run.Id).ToString();
        _notifications.Show(new Toast(shown.Title, shown.Body, activation)
        {
            Buttons = [new ToastButton(_strings.Text("Toast_OpenDetails"), activation)],
        });
    }

    /// <summary>"Backup of Docs": the run's kind and its plan, or its repository for a run of no plan.</summary>
    private string Subject(RunInfo run) =>
        _strings.Format("Toast_RunSubject", RunText.Kind(_strings, run.Kind), run.PlanName.Length > 0 ? run.PlanName : run.RepositoryName);

    /// <summary>
    /// A run on a repository a drive-connect backup used ended: once no run uses the repository and no retention forget
    /// is still to follow, the drive is safe to unplug.
    /// </summary>
    private void OnDriveRunEnded(RunInfo run)
    {
        if (!_driveRepositories.TryGetValue(run.RepositoryId, out var forgetsToCome))
        {
            return;
        }

        if (run is { Kind: RunKind.Backup, Status: RunStatus.Succeeded, SnapshotId.Length: > 0 })
        {
            // A fully successful plan backup is followed by the forget that applies the plan's retention policy.
            if (run.PlanId.Length > 0)
            {
                forgetsToCome.Add(run.PlanId);
            }
        }
        else if (run is { Kind: RunKind.Forget, Trigger: RunTrigger.Retention })
        {
            forgetsToCome.Remove(run.PlanId);
        }

        if (forgetsToCome.Count > 0 || _session.Live.ActiveRuns.Values.Any(active => active.Run.RepositoryId == run.RepositoryId))
        {
            return;
        }

        _driveRepositories.Remove(run.RepositoryId);
        if (Preferences.DriveBackups)
        {
            _notifications.Show(new Toast(
                _strings.Format("Toast_SafeToUnplug_Title", run.RepositoryName),
                _strings.Text("Toast_SafeToUnplug_Body"),
                new AppActivation(PageKind.Home).ToString()));
        }
    }

    /// <summary>
    /// One toast per newer version the service offers: the version told about is kept in the app's settings, so a version
    /// found again (the next day, or after the app restarted) is not told twice.
    /// </summary>
    private void CheckUpdate()
    {
        var settings = _settings.Load();
        if (!settings.Notifications.UpdateAvailable || UpdateInfo.Available(_session.Live.Update) is not { } release
            || string.Equals(settings.UpdateToastShownFor, release.Version, StringComparison.Ordinal))
        {
            return;
        }

        _settings.Save(settings with { UpdateToastShownFor = release.Version });
        var activation = new AppActivation(PageKind.Settings).ToString();
        _notifications.Show(new Toast(
            _strings.Format("Toast_UpdateAvailable_Title", release.Version),
            _strings.Text("Toast_UpdateAvailable_Body"),
            activation)
        {
            Buttons = [new ToastButton(_strings.Text("Toast_OpenSettings"), activation)],
        });
    }

    /// <summary>Reminds of each of the user's plans without a successful backup for the set number of days, once a local day.</summary>
    private void CheckStaleProtection()
    {
        var settings = _settings.Load();
        var preferences = settings.Notifications;
        if (!preferences.StaleProtection || !_session.Live.IsCurrent)
        {
            return;
        }

        var now = _time.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _time.LocalTimeZone).DateTime);
        var shown = new Dictionary<string, DateOnly>(settings.StaleRemindersShown, StringComparer.Ordinal);
        var changed = false;
        foreach (var plan in _session.Live.Plans.Values.Where(p => CurrentUser.Owns(p.OwnerSid)).OrderBy(p => p.Definition.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var since = (plan.LastSucceededAt ?? plan.CreatedAt)?.ToDateTimeOffset();
            if (since is null)
            {
                continue;
            }

            var days = (int)Math.Floor((now - since.Value).TotalDays);
            if (days < Math.Max(1, preferences.StaleProtectionDays) || shown.GetValueOrDefault(plan.Id) == today)
            {
                continue;
            }

            shown[plan.Id] = today;
            changed = true;
            var body = plan.LastSucceededAt is { } last
                ? _strings.Format("Toast_StaleProtection_Body", TimeText.Local(last, _time.LocalTimeZone))
                : _strings.Text("Toast_StaleProtection_NeverBody");
            _notifications.Show(new Toast(
                _strings.Format("Toast_StaleProtection_Title", plan.Definition.Name, days.ToString(CultureInfo.CurrentCulture)),
                body,
                new AppActivation(PageKind.Home).ToString()));
        }

        if (changed)
        {
            // Forget reminders of plans that are gone, so the file does not grow.
            foreach (var gone in shown.Keys.Where(id => !_session.Live.Plans.ContainsKey(id)).ToList())
            {
                shown.Remove(gone);
            }

            _settings.Save(_settings.Load() with { StaleRemindersShown = shown });
        }
    }
}
