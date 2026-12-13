using System.Collections.ObjectModel;
using System.ComponentModel;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// The Restore screen: pick a repository (and a plan), pick a point in time on the timeline, browse that snapshot in the
/// flattened tree and restore what is checked there. The service decides what the caller may see:
/// a standard user's timeline holds only their own snapshots (ADR 0008).
/// </summary>
public sealed partial class RestoreViewModel : ObservableObject, IDisposable
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly TimeProvider _time;
    private readonly PlanChoice _allPlans;
    private List<PlanInfo> _plans = [];
    private bool _refreshing;
    private int _timelineVersion;
    private int _refreshVersion;

    public RestoreViewModel(ServiceSession session, IStrings strings, IPickers pickers, ILauncher launcher, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        _session = session;
        _strings = strings;
        _time = time;
        _allPlans = new PlanChoice(null, strings.Text("Restore_AllPlans"));
        Plans.Add(_allPlans);
        _selectedPlan = _allPlans;
        Tree = new SnapshotTree(session, strings, time);
        _pickers = pickers;
        _launcher = launcher;
        ConflictChoices =
        [
            new(RestoreConflictPolicy.KeepBoth, strings.Text("Restore_Conflict_KeepBoth")),
            new(RestoreConflictPolicy.Skip, strings.Text("Restore_Conflict_Skip")),
            new(RestoreConflictPolicy.Overwrite, strings.Text("Restore_Conflict_Overwrite")),
        ];
        SelectedConflict = ConflictChoices[0];
        Tree.PropertyChanged += OnTreeChanged;
        InitializeHistory();
        _session.PropertyChanged += OnSessionChanged;
        _session.Live.Changed += OnLiveChanged;
        UpdateRole();
        if (_session.State == ServiceConnectionState.Connected)
        {
            RefreshCommand.Execute(null);
        }
    }

    /// <summary>Stops following the session: the window that showed this ViewModel was replaced (a language switch) or closed.</summary>
    public void Dispose()
    {
        _session.PropertyChanged -= OnSessionChanged;
        _session.Live.Changed -= OnLiveChanged;
        _timeLeftTick?.Dispose();

        // A refresh or timeline load still in flight finds itself outdated and changes nothing when it completes.
        _refreshVersion++;
        _timelineVersion++;
    }

    /// <summary>The selected snapshot, as a flattened tree; what is checked there is what a restore restores.</summary>
    public SnapshotTree Tree { get; }

    /// <summary>The registered repositories.</summary>
    public ObservableCollection<RepositoryChoice> Repositories { get; } = [];

    /// <summary>"Every snapshot", then the plans that back up into the selected repository.</summary>
    public ObservableCollection<PlanChoice> Plans { get; } = [];

    /// <summary>The selected repository's snapshots (of the selected plan), grouped by local day, newest first.</summary>
    public ObservableCollection<TimelineDay> Timeline { get; } = [];

    /// <summary>The repository whose snapshots the timeline shows.</summary>
    [ObservableProperty]
    public partial RepositoryChoice? SelectedRepository { get; set; }

    /// <summary>The plan the timeline is narrowed to.</summary>
    public PlanChoice SelectedPlan
    {
        get => _selectedPlan;
        set
        {
            if (SetProperty(ref _selectedPlan, value ?? _allPlans) && !_refreshing)
            {
                _ = LoadTimelineAsync();
            }
        }
    }

    private PlanChoice _selectedPlan;

    /// <summary>The snapshot being browsed.</summary>
    [ObservableProperty]
    public partial TimelineSnapshot? SelectedSnapshot { get; set; }

    /// <summary>Whether the timeline is being read.</summary>
    [ObservableProperty]
    public partial bool IsLoadingTimeline { get; private set; }

    /// <summary>Why the repositories or the timeline could not be read; empty when they could.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; private set; } = string.Empty;

    /// <summary>Whether there is an error to show.</summary>
    public bool HasError => Error.Length > 0;

    /// <summary>Reads the repositories, the plans and the timeline again, keeping what is selected where it still exists.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RefreshAsync()
    {
        if (_session.State != ServiceConnectionState.Connected)
        {
            return;
        }

        var version = ++_refreshVersion;
        IsLoadingTimeline = true;
        ListRepositoriesReply repositories;
        List<PlanInfo> plans;
        try
        {
            repositories = await new Contracts.Repositories.RepositoriesClient(_session.Channel).ListAsync(new ListRepositoriesRequest()).ConfigureAwait(true);
            plans = [.. (await new Contracts.Plans.PlansClient(_session.Channel).ListAsync(new ListPlansRequest()).ConfigureAwait(true)).Plans];
        }
        catch (RpcException ex)
        {
            if (version == _refreshVersion)
            {
                Error = _strings.Format("Restore_LoadFailed", ServiceText.Of(_strings, ex));
                IsLoadingTimeline = false;
            }

            return;
        }

        // A refresh started meanwhile (a reconnect, the user) has the newer lists.
        if (version != _refreshVersion)
        {
            return;
        }

        _refreshing = true;
        try
        {
            _plans = plans;
            var selectedId = SelectedRepository?.Id;
            Repositories.Clear();
            foreach (var repository in repositories.Repositories.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                Repositories.Add(new RepositoryChoice(repository, repository.Name));
            }

            SelectedRepository = Repositories.FirstOrDefault(r => r.Id == selectedId) ?? Repositories.FirstOrDefault();
            FillPlans();
            Error = string.Empty;
        }
        finally
        {
            _refreshing = false;
        }

        await LoadTimelineAsync().ConfigureAwait(true);
    }

    partial void OnSelectedRepositoryChanged(RepositoryChoice? value)
    {
        if (!_refreshing)
        {
            _refreshing = true;
            try
            {
                FillPlans();
            }
            finally
            {
                _refreshing = false;
            }

            _ = LoadTimelineAsync();
        }
    }

    partial void OnSelectedSnapshotChanged(TimelineSnapshot? value)
    {
        RestoreCommand.NotifyCanExecuteChanged();
        _ = Tree.ShowAsync(SelectedRepository?.Id ?? string.Empty, value?.Id);
    }

    private void FillPlans()
    {
        var selectedId = SelectedPlan.Id;
        while (Plans.Count > 1)
        {
            Plans.RemoveAt(Plans.Count - 1);
        }

        foreach (var plan in _plans.Where(p => p.RepositoryId == SelectedRepository?.Id).OrderBy(p => p.Definition.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            Plans.Add(new PlanChoice(plan.Id, plan.Definition.Name));
        }

        SelectedPlan = Plans.FirstOrDefault(p => p.Id is not null && p.Id == selectedId) ?? _allPlans;
    }

    private async Task LoadTimelineAsync()
    {
        var version = ++_timelineVersion;
        var repository = SelectedRepository;
        if (repository is null)
        {
            Timeline.Clear();
            SelectedSnapshot = null;
            IsLoadingTimeline = false;
            return;
        }

        IsLoadingTimeline = true;
        try
        {
            var reply = await new Contracts.Snapshots.SnapshotsClient(_session.Channel)
                .ListAsync(new ListSnapshotsRequest { Repository = repository.Id, Plan = SelectedPlan.Id ?? string.Empty })
                .ConfigureAwait(true);
            if (version != _timelineVersion)
            {
                return;
            }

            ShowTimeline(reply.Snapshots);
            Error = string.Empty;
        }
        catch (RpcException ex)
        {
            if (version == _timelineVersion)
            {
                Timeline.Clear();
                SelectedSnapshot = null;
                Error = _strings.Format("Restore_LoadFailed", ServiceText.Of(_strings, ex));
            }
        }
        finally
        {
            if (version == _timelineVersion)
            {
                IsLoadingTimeline = false;
            }
        }
    }

    private void ShowTimeline(IEnumerable<Snapshot> snapshots)
    {
        var zone = _time.LocalTimeZone;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
        var items = snapshots
            .Select(s =>
            {
                var time = TimeZoneInfo.ConvertTime(s.Time.ToDateTimeOffset(), zone);
                var size = s.Summary?.BytesAdded ?? 0;
                return new TimelineSnapshot(
                    s.Id, time, TimeText.TimeOfDay(time), s.Outcome, RestoreText.Outcome(_strings, s.Outcome), size, _strings.Format("Restore_SnapshotSize", SizeText.Of(_strings, size)),
                    s.Plan?.Name ?? string.Empty, [.. s.Paths]);
            })
            .OrderByDescending(s => s.Time);
        var selectedId = SelectedSnapshot?.Id;
        Timeline.Clear();
        foreach (var day in items.GroupBy(s => DateOnly.FromDateTime(s.Time.DateTime)))
        {
            Timeline.Add(new TimelineDay(day.Key, RestoreText.Day(_strings, day.Key, today), [.. day]));
        }

        var all = Timeline.SelectMany(d => d.Snapshots).ToList();
        SelectedSnapshot = all.FirstOrDefault(s => s.Id == selectedId) ?? all.FirstOrDefault();
    }

    /// <summary>
    /// A repository's index is complete: the history and the search, which may have left out what was not indexed yet,
    /// are read again, now from the index and with the building note gone; the tree only loses its note.
    /// </summary>
    private void OnLiveChanged(object? sender, ServiceEvent e)
    {
        if (e.SnapshotIndexChanged is not { Building: false } index)
        {
            return;
        }

        Tree.OnIndexComplete(index.RepositoryId);

        if (History.IndexBuilding && History.Repository == index.RepositoryId)
        {
            _ = History.ShowAsync(index.RepositoryId, History.Path);
        }

        if (_search is { IndexBuilding: true, IsSearching: false })
        {
            _search.SearchCommand.Execute(null);
        }
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        UpdateRole();
        if (e.PropertyName == nameof(ServiceSession.State) && _session.State == ServiceConnectionState.Connected)
        {
            RefreshCommand.Execute(null);
        }
    }
}
