using ShadowBackup.Contracts;

namespace ShadowBackup.App.Services;

/// <summary>A run in progress as the feed last told it: the run and its latest progress (<see langword="null"/> before any).</summary>
public sealed record LiveRun(RunInfo Run, RunProgressEvent? Progress);

/// <summary>
/// What the service's event feed (<c>Events.Watch</c>) says right now: the runs in progress with their latest progress,
/// the plans and the repositories this user may see. <see cref="ServiceSession"/> owns it and applies each event on the
/// UI thread; ViewModels read it and refresh on <see cref="Changed"/>. Each new connection starts again from the feed's
/// snapshot, so it is consistent after the service restarts without polling.
/// </summary>
public sealed class LiveState
{
    private readonly Dictionary<string, LiveRun> _runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PlanInfo> _plans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RepositoryInfo> _repositories = new(StringComparer.Ordinal);

    /// <summary>Raised after each event was applied, with that event (a snapshot when the state was replaced).</summary>
    public event EventHandler<ServiceEvent>? Changed;

    /// <summary>Whether the state comes from the feed of the current connection; <see langword="false"/> before the first snapshot and while the service is lost.</summary>
    public bool IsCurrent { get; private set; }

    /// <summary>The runs in progress, by run ID.</summary>
    public IReadOnlyDictionary<string, LiveRun> ActiveRuns => _runs;

    /// <summary>The plans, by plan ID.</summary>
    public IReadOnlyDictionary<string, PlanInfo> Plans => _plans;

    /// <summary>The registered repositories, by repository ID.</summary>
    public IReadOnlyDictionary<string, RepositoryInfo> Repositories => _repositories;

    /// <summary>Applies one event of the feed. Events are applied by ID, so one that repeats the snapshot changes nothing.</summary>
    public void Apply(ServiceEvent serviceEvent)
    {
        ArgumentNullException.ThrowIfNull(serviceEvent);
        switch (serviceEvent.EventCase)
        {
            case ServiceEvent.EventOneofCase.Snapshot:
                _runs.Clear();
                _plans.Clear();
                _repositories.Clear();
                foreach (var active in serviceEvent.Snapshot.ActiveRuns)
                {
                    _runs[active.Run.Id] = new LiveRun(active.Run, active.Progress);
                }

                foreach (var plan in serviceEvent.Snapshot.Plans)
                {
                    _plans[plan.Id] = plan;
                }

                foreach (var repository in serviceEvent.Snapshot.Repositories)
                {
                    _repositories[repository.Id] = repository;
                }

                IsCurrent = true;
                break;
            case ServiceEvent.EventOneofCase.RunStarted:
                _runs[serviceEvent.RunStarted.Id] = new LiveRun(serviceEvent.RunStarted, _runs.GetValueOrDefault(serviceEvent.RunStarted.Id)?.Progress);
                break;
            case ServiceEvent.EventOneofCase.RunProgress:
                if (_runs.TryGetValue(serviceEvent.RunProgress.RunId, out var progressing))
                {
                    _runs[progressing.Run.Id] = progressing with { Progress = serviceEvent.RunProgress };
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
                break;
            default:
                // An event this app does not know yet (a newer service): nothing to apply.
                return;
        }

        Changed?.Invoke(this, serviceEvent);
    }

    /// <summary>The feed of the current connection ended (the service went away); the state stays as last known until the next snapshot.</summary>
    internal void Lost() => IsCurrent = false;
}
