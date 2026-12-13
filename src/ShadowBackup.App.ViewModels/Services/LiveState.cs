using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Services;

/// <summary>A run in progress as the feed last told it: the run and its latest progress (<see langword="null"/> before any).</summary>
public sealed record LiveRun(RunInfo Run, RunProgressEvent? Progress);

/// <summary>
/// What the service's event feed (<c>Events.Watch</c>) says right now: the runs in progress with their latest progress,
/// the plans and the repositories this user may see, and the service's update status. <see cref="ServiceSession"/> owns it and applies each event on the
/// UI thread; ViewModels read it and refresh on <see cref="Changed"/>. Each new connection starts again from the feed's
/// initial state, so it is consistent after the service restarts without polling. It also keeps one
/// <see cref="TimeLeft"/> per backup in progress, fed by every progress the feed reports, so every screen that shows a
/// run's time left (Home, the update dialog) shows the same.
/// </summary>
public sealed class LiveState(TimeProvider time)
{
    private readonly Dictionary<string, LiveRun> _runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PlanInfo> _plans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RepositoryInfo> _repositories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RepositoryUsage> _usage = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TimeLeft> _timeLeft = new(StringComparer.Ordinal);

    /// <summary>Raised after each event was applied, with that event (the initial state when the state was replaced).</summary>
    public event EventHandler<ServiceEvent>? Changed;

    /// <summary>Whether the state comes from the feed of the current connection; <see langword="false"/> before the first initial state and while the service is lost.</summary>
    public bool IsCurrent { get; private set; }

    /// <summary>The runs in progress, by run ID.</summary>
    public IReadOnlyDictionary<string, LiveRun> ActiveRuns => _runs;

    /// <summary>The plans, by plan ID.</summary>
    public IReadOnlyDictionary<string, PlanInfo> Plans => _plans;

    /// <summary>The registered repositories, by repository ID.</summary>
    public IReadOnlyDictionary<string, RepositoryInfo> Repositories => _repositories;

    /// <summary>Each repository's usage as last measured (with this user's logical size), by repository ID; absent before its first measurement.</summary>
    public IReadOnlyDictionary<string, RepositoryUsage> Usage => _usage;

    /// <summary>The update check's status (a newer release on offer, the last check); <see langword="null"/> before the first initial state.</summary>
    public UpdateStatus? Update { get; private set; }

    /// <summary>
    /// About how long the run <paramref name="runId"/> has left (<see cref="TimeLeft.Estimate"/>); <see langword="null"/>
    /// without an estimate, for a run that is not a backup in progress, and for a backup before its sources are counted.
    /// </summary>
    public TimeSpan? TimeLeftOf(string runId) => _timeLeft.GetValueOrDefault(runId)?.Estimate();

    /// <summary>Applies one event of the feed. Events are applied by ID, so one that repeats the initial state changes nothing.</summary>
    public void Apply(ServiceEvent serviceEvent)
    {
        ArgumentNullException.ThrowIfNull(serviceEvent);
        switch (serviceEvent.EventCase)
        {
            case ServiceEvent.EventOneofCase.InitialState:
                _runs.Clear();
                _plans.Clear();
                // A reconnect keeps the samples of runs still in progress.
                foreach (var gone in _timeLeft.Keys.Where(id => !serviceEvent.InitialState.ActiveRuns.Any(active => active.Run.Id == id)).ToList())
                {
                    _timeLeft.Remove(gone);
                }

                _repositories.Clear();
                _usage.Clear();
                foreach (var active in serviceEvent.InitialState.ActiveRuns)
                {
                    _runs[active.Run.Id] = new LiveRun(active.Run, active.Progress);
                    Sample(active.Run.Id, active.Progress);
                }

                foreach (var plan in serviceEvent.InitialState.Plans)
                {
                    _plans[plan.Id] = plan;
                }

                foreach (var repository in serviceEvent.InitialState.Repositories)
                {
                    _repositories[repository.Id] = repository;
                }

                foreach (var usage in serviceEvent.InitialState.RepositoryUsage)
                {
                    _usage[usage.RepositoryId] = usage;
                }

                Update = serviceEvent.InitialState.UpdateStatus;
                IsCurrent = true;
                break;
            case ServiceEvent.EventOneofCase.RunStarted:
                _runs[serviceEvent.RunStarted.Id] = new LiveRun(serviceEvent.RunStarted, _runs.GetValueOrDefault(serviceEvent.RunStarted.Id)?.Progress);
                break;
            case ServiceEvent.EventOneofCase.RunProgress:
                if (_runs.TryGetValue(serviceEvent.RunProgress.RunId, out var progressing))
                {
                    _runs[progressing.Run.Id] = progressing with { Progress = serviceEvent.RunProgress };
                    Sample(progressing.Run.Id, serviceEvent.RunProgress);
                }

                break;
            case ServiceEvent.EventOneofCase.RunWarnings:
                if (_runs.TryGetValue(serviceEvent.RunWarnings.RunId, out var warned))
                {
                    var run = warned.Run.Clone();
                    run.WarningCount = serviceEvent.RunWarnings.WarningCount;
                    _runs[run.Id] = warned with { Run = run };
                }

                break;
            case ServiceEvent.EventOneofCase.RunEnded:
                _runs.Remove(serviceEvent.RunEnded.Id);
                _timeLeft.Remove(serviceEvent.RunEnded.Id);
                break;
            case ServiceEvent.EventOneofCase.PlanCreated:
                _plans[serviceEvent.PlanCreated.Id] = serviceEvent.PlanCreated;
                break;
            case ServiceEvent.EventOneofCase.PlanChanged:
                _plans[serviceEvent.PlanChanged.Id] = serviceEvent.PlanChanged;
                break;
            case ServiceEvent.EventOneofCase.PlanPaused:
                _plans[serviceEvent.PlanPaused.Id] = serviceEvent.PlanPaused;
                break;
            case ServiceEvent.EventOneofCase.PlanResumed:
                _plans[serviceEvent.PlanResumed.Id] = serviceEvent.PlanResumed;
                break;
            case ServiceEvent.EventOneofCase.PlanWaitingChanged:
                _plans[serviceEvent.PlanWaitingChanged.Id] = serviceEvent.PlanWaitingChanged;
                break;
            case ServiceEvent.EventOneofCase.PlanDeleted:
                _plans.Remove(serviceEvent.PlanDeleted.PlanId);
                break;
            case ServiceEvent.EventOneofCase.RepositoryAdded:
                _repositories[serviceEvent.RepositoryAdded.Id] = serviceEvent.RepositoryAdded;
                break;
            case ServiceEvent.EventOneofCase.RepositoryChanged:
                _repositories[serviceEvent.RepositoryChanged.Id] = serviceEvent.RepositoryChanged;
                break;
            case ServiceEvent.EventOneofCase.RepositoryRemoved:
                _repositories.Remove(serviceEvent.RepositoryRemoved.Id);
                _usage.Remove(serviceEvent.RepositoryRemoved.Id);
                break;
            case ServiceEvent.EventOneofCase.RepositoryUsageChanged:
                _usage[serviceEvent.RepositoryUsageChanged.RepositoryId] = serviceEvent.RepositoryUsageChanged;
                break;
            case ServiceEvent.EventOneofCase.UpdateStatusChanged:
                Update = serviceEvent.UpdateStatusChanged;
                break;
            case ServiceEvent.EventOneofCase.UpdateAvailable:
                // The status that follows carries the release; the event itself is for the toast.
                break;
            case ServiceEvent.EventOneofCase.SnapshotIndexChanged:
                // Nothing kept: the screens that read from the index ask again (RestoreViewModel).
                break;
            default:
                // An event this app does not know yet (a newer service): nothing to apply.
                return;
        }

        Changed?.Invoke(this, serviceEvent);
    }

    /// <summary>Feeds a backup's progress, once its sources are counted, to its run's <see cref="TimeLeft"/>.</summary>
    private void Sample(string runId, RunProgressEvent? progress)
    {
        if (progress is not { ProgressCase: RunProgressEvent.ProgressOneofCase.Backup, Backup: { CountingFinished: true } backup })
        {
            return;
        }

        if (!_timeLeft.TryGetValue(runId, out var timeLeft))
        {
            _timeLeft[runId] = timeLeft = new TimeLeft(time);
        }

        timeLeft.Add(backup.BytesRead + backup.BytesReused, backup.TotalBytes);
    }

    /// <summary>The feed of the current connection ended (the service went away); the state stays as last known until the next initial state.</summary>
    internal void Lost() => IsCurrent = false;
}
