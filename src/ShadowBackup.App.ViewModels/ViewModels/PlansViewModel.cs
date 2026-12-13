using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// Plans: everything <c>plan create/list/show/edit/pause/resume/delete/run</c> does. The list shows each plan's status,
/// last result and next run; a standard user sees their own plans, an administrator every plan with its owner (the
/// service filters). The create/edit form is <see cref="Editor"/>; a plan's recent runs are <see cref="RecentRuns"/>.
/// The list follows the service's event feed (<see cref="ServiceSession.Live"/>): plans created, changed, paused or
/// deleted elsewhere, and each plan's backups starting and ending, show without a refresh.
/// </summary>
public sealed partial class PlansViewModel : ObservableObject, IDisposable
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly IPickers _pickers;
    private readonly IConfirmations _confirmations;
    private readonly IKnownFolders _knownFolders;

    // Whether the list has loaded once (so an empty list means no plans, not "not loaded yet").
    private bool _loaded;

    // Whether the starting points were listed (once: the known folders do not change while the app runs).
    private bool _startingPointsListed;

    // Each refresh starts a new generation; replies of older ones are dropped.
    private int _generation;

    // Plans this window deleted whose plan_deleted the feed has not told yet: a change of the plan the feed sent before
    // it (the end of its last backup) must not bring the row back.
    private readonly HashSet<string> _deletedHere = new(StringComparer.Ordinal);

    public PlansViewModel(ServiceSession session, IStrings strings, IPickers pickers, IConfirmations confirmations, IKnownFolders knownFolders)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(pickers);
        ArgumentNullException.ThrowIfNull(confirmations);
        ArgumentNullException.ThrowIfNull(knownFolders);
        _session = session;
        _strings = strings;
        _pickers = pickers;
        _confirmations = confirmations;
        _knownFolders = knownFolders;
        Plans.CollectionChanged += OnPlansChanged;
        _session.PropertyChanged += OnSessionChanged;
        _session.Live.Changed += OnLiveChanged;
    }

    /// <summary>Stops following the session: the window that showed this ViewModel was replaced (a language switch) or closed.</summary>
    public void Dispose()
    {
        _session.PropertyChanged -= OnSessionChanged;
        _session.Live.Changed -= OnLiveChanged;
    }

    /// <summary>The plans the user may see, by name.</summary>
    public ObservableCollection<PlanItem> Plans { get; } = [];

    /// <summary>Whether the user has no plan (the list loaded and is empty): the screen shows the empty state and <see cref="StartingPoints"/>.</summary>
    public bool IsEmpty => _loaded && Plans.Count == 0;

    /// <summary>Ready-made plans to start from while there is none: each suggested folder, then a folder of the user's choice.</summary>
    public ObservableCollection<PlanStartingPoint> StartingPoints { get; } = [];

    /// <summary>Whether the list shows owners (the user is an administrator, so sees every account's plans).</summary>
    public bool ShowsOwners => _session.IsAdministrator;

    /// <summary>Why the last action failed; empty when it did not.</summary>
    [ObservableProperty]
    public partial string ErrorMessage { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    /// <summary>The create/edit form when open; <see langword="null"/> otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SidePanel))]
    public partial PlanEditorViewModel? Editor { get; private set; }

    /// <summary>The plan whose deletion waits for the user's confirmation; <see langword="null"/> when none does.</summary>
    [ObservableProperty]
    public partial PlanItem? PendingDelete { get; private set; }

    /// <summary>What deleting <see cref="PendingDelete"/> does (its snapshots stay in the repository), to confirm.</summary>
    [ObservableProperty]
    public partial string DeleteConfirmation { get; private set; } = string.Empty;

    /// <summary>The plan whose recent runs are shown; <see langword="null"/> when none is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SidePanel))]
    public partial PlanItem? RecentRunsPlan { get; private set; }

    /// <summary>What the side panel shows: the form while it is open, else the recent runs while a plan's are shown.</summary>
    public PlansSidePanel SidePanel =>
        Editor is not null ? PlansSidePanel.Editor : RecentRunsPlan is not null ? PlansSidePanel.RecentRuns : PlansSidePanel.None;

    /// <summary>The recent runs of <see cref="RecentRunsPlan"/>, newest first.</summary>
    public ObservableCollection<RunRow> RecentRuns { get; } = [];

    /// <summary>How many runs <see cref="RecentRuns"/> shows.</summary>
    public int RecentRunCount { get; set; } = 20;

    /// <summary>Loads the plans again, with each one's latest backup (or its backup in progress).</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        var generation = ++_generation;
        IsLoading = true;
        try
        {
            var reply = await PlansClient().ListAsync(new ListPlansRequest()).ResponseAsync.ConfigureAwait(true);
            // In the user's alphabet (the service lists them in its own, culture-independent order).
            var items = reply.Plans
                .OrderBy(plan => plan.Definition.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(plan => Item(plan, LastBackupOf(plan)))
                .ToList();

            if (generation == _generation)
            {
                Plans.ReplaceWith(items);
                _loaded = true;
                OnPropertyChanged(nameof(IsEmpty));
                OnPropertyChanged(nameof(ShowsOwners));
                ErrorMessage = string.Empty;
                if (items.Count == 0)
                {
                    await ListStartingPointsAsync().ConfigureAwait(true);
                }
            }
        }
        catch (RpcException ex) when (generation == _generation)
        {
            ErrorMessage = ServiceText.Of(_strings, ex);
        }
        finally
        {
            if (generation == _generation)
            {
                IsLoading = false;
            }
        }
    }

    /// <summary>Opens the form for a new plan.</summary>
    [RelayCommand]
    public Task NewPlanAsync() => OpenEditorAsync(new PlanEditorViewModel(_session, _strings, _pickers, existing: null));

    /// <summary>
    /// Opens the form for a new plan filled in from <paramref name="point"/>: its folder (asking for one when it has
    /// none; nothing opens if the user cancels), schedule and what it keeps.
    /// </summary>
    [RelayCommand]
    public async Task StartFromAsync(PlanStartingPoint point)
    {
        ArgumentNullException.ThrowIfNull(point);
        if ((point.Path ?? await _pickers.PickFolderAsync().ConfigureAwait(true)) is not { } folder)
        {
            return;
        }

        var editor = new PlanEditorViewModel(_session, _strings, _pickers, existing: null);
        point.Fill(editor, folder);
        await OpenEditorAsync(editor).ConfigureAwait(true);
    }

    /// <summary>Opens the form on <paramref name="plan"/> as the service has it now.</summary>
    [RelayCommand]
    public async Task EditAsync(PlanItem plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        try
        {
            var current = (await PlansClient().GetAsync(new GetPlanRequest { Plan = plan.Id }).ResponseAsync.ConfigureAwait(true)).Plan;
            await OpenEditorAsync(new PlanEditorViewModel(_session, _strings, _pickers, current)).ConfigureAwait(true);
        }
        catch (RpcException ex)
        {
            ErrorMessage = ServiceText.Of(_strings, ex);
        }
    }

    /// <summary>Closes the form without saving.</summary>
    [RelayCommand]
    public void CloseEditor() => Editor = null;

    /// <summary>Saves the form; once the service saved the plan the form closes and the list shows it.</summary>
    [RelayCommand]
    public async Task<bool> SaveEditorAsync()
    {
        if (Editor is not { } editor || !await editor.SaveAsync().ConfigureAwait(true))
        {
            return false;
        }

        if (Editor == editor)
        {
            CloseEditor();
        }

        await RefreshAsync().ConfigureAwait(true);
        return true;
    }

    [RelayCommand]
    public Task PauseAsync(PlanItem plan) => ActAsync(plan, async client => (await client.PauseAsync(new PausePlanRequest { Plan = plan.Id }).ResponseAsync.ConfigureAwait(true)).Plan);

    [RelayCommand]
    public Task ResumeAsync(PlanItem plan) => ActAsync(plan, async client => (await client.ResumeAsync(new ResumePlanRequest { Plan = plan.Id }).ResponseAsync.ConfigureAwait(true)).Plan);

    /// <summary>"Back up now": starts a backup of <paramref name="plan"/> and returns once it has started (it goes on in the service).</summary>
    [RelayCommand]
    public async Task RunNowAsync(PlanItem plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        try
        {
            RunInfo? started = null;
            using (var call = PlansClient().Run(new RunPlanRequest { Plan = plan.Id }))
            {
                if (await call.ResponseStream.MoveNext(CancellationToken.None).ConfigureAwait(true))
                {
                    started = call.ResponseStream.Current.Started;
                }
            }

            // Leaving the stream does not stop the run.
            ErrorMessage = string.Empty;
            if (started is not null)
            {
                Replace(Item(plan.Info, started));
            }
        }
        catch (RpcException ex)
        {
            ErrorMessage = ServiceText.Of(_strings, ex);
        }
    }

    /// <summary>Asks to delete <paramref name="plan"/>: <see cref="DeleteConfirmation"/> explains what it does.</summary>
    public void RequestDelete(PlanItem plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        PendingDelete = plan;
        DeleteConfirmation = _strings.Format("Plans_DeleteConfirmation", plan.Repository);
    }

    public void CancelDelete()
    {
        PendingDelete = null;
        DeleteConfirmation = string.Empty;
    }

    /// <summary>Deletes the plan the user confirmed; its snapshots stay in the repository.</summary>
    public async Task ConfirmDeleteAsync()
    {
        if (PendingDelete is not { } plan)
        {
            return;
        }

        CancelDelete();
        try
        {
            await PlansClient().DeleteAsync(new DeletePlanRequest { Plan = plan.Id }).ResponseAsync.ConfigureAwait(true);
            ErrorMessage = string.Empty;
            _deletedHere.Add(plan.Id);
            if (Plans.FirstOrDefault(p => p.Id == plan.Id) is { } shown)
            {
                Plans.Remove(shown);
            }

            if (RecentRunsPlan?.Id == plan.Id)
            {
                CloseRecentRuns();
            }
        }
        catch (RpcException ex)
        {
            ErrorMessage = ServiceText.Of(_strings, ex);
        }
    }

    /// <summary>"Delete": asks the user (the plan's snapshots stay in the repository), then deletes the plan.</summary>
    [RelayCommand]
    private async Task DeleteAsync(PlanItem plan)
    {
        RequestDelete(plan);
        var answer = await _confirmations.AskAsync(new Confirmation(
            _strings.Format("Plans_DeleteTitle", plan.Name), DeleteConfirmation, _strings.Text("Plans_DeleteConfirm"), _strings.Text("Plans_DeleteCancel"))).ConfigureAwait(true);
        if (answer.Confirmed)
        {
            await ConfirmDeleteAsync().ConfigureAwait(true);
        }
        else
        {
            CancelDelete();
        }
    }

    /// <summary>Shows <paramref name="plan"/>'s recent runs (Activity's plan filter).</summary>
    [RelayCommand]
    public async Task ShowRecentRunsAsync(PlanItem plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        RecentRunsPlan = plan;
        RecentRuns.Clear();
        try
        {
            var reply = await RunsClient().ListAsync(new ListRunsRequest { Plan = plan.Id, Limit = (uint)Math.Max(1, RecentRunCount) }).ResponseAsync.ConfigureAwait(true);
            if (RecentRunsPlan == plan)
            {
                var now = DateTimeOffset.UtcNow;
                RecentRuns.ReplaceWith(reply.Runs.Select(run => new RunRow(run, _strings, now)));
            }
        }
        catch (RpcException ex)
        {
            ErrorMessage = ServiceText.Of(_strings, ex);
        }
    }

    [RelayCommand]
    public void CloseRecentRuns()
    {
        RecentRunsPlan = null;
        RecentRuns.Clear();
    }

    /// <summary>Once the service says whether the user is an administrator, the list shows owners (or stops).</summary>
    private void OnSessionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ServiceSession.Status) || Plans.Count == 0 || Plans[0].Owner.Length > 0 == ShowsOwners)
        {
            return;
        }

        Plans.ReplaceWith([.. Plans.Select(plan => Item(plan.Info, plan.LastBackup))]);
        OnPropertyChanged(nameof(ShowsOwners));
    }

    /// <summary>Lists the starting points once: the setup wizard's suggested folders, then a folder of the user's choice; sizes follow.</summary>
    private async Task ListStartingPointsAsync()
    {
        if (_startingPointsListed)
        {
            return;
        }

        _startingPointsListed = true;
        IReadOnlyList<KnownFolder> folders;
        try
        {
            folders = await Task.Run(() => SourceSuggestions.Of(_knownFolders)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            folders = [];
        }

        var points = folders.Select(folder => PlanStartingPoint.Daily(this, _strings, folder.Path)).ToList();
        StartingPoints.ReplaceWith([.. points, PlanStartingPoint.Hourly(this, _strings)]);
        foreach (var point in points)
        {
            _ = MeasureAsync(point);
        }
    }

    private async Task MeasureAsync(PlanStartingPoint point)
    {
        var bytes = await Task.Run(() => SourceSuggestions.SizeOf(point.Path!)).ConfigureAwait(true);
        point.Note = _strings.Format("Plans_StartingPoint_Size", SizeText.Of(_strings, bytes));
    }

    /// <summary>The last plan went (deleted here or elsewhere): the empty state shows, with its starting points.</summary>
    private void OnPlansChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(IsEmpty));
        if (IsEmpty)
        {
            _ = ListStartingPointsAsync();
        }
    }

    private async Task OpenEditorAsync(PlanEditorViewModel editor)
    {
        Editor = editor;
        await editor.LoadAsync().ConfigureAwait(true);
    }

    private async Task ActAsync(PlanItem plan, Func<Contracts.Plans.PlansClient, Task<PlanInfo>> act)
    {
        ArgumentNullException.ThrowIfNull(plan);
        try
        {
            var changed = await act(PlansClient()).ConfigureAwait(true);
            ErrorMessage = string.Empty;
            Replace(Item(changed, LastBackupOf(changed)));
        }
        catch (RpcException ex)
        {
            ErrorMessage = ServiceText.Of(_strings, ex);
        }
    }

    /// <summary>Applies a change the event feed told: a plan's new state, or one of its backups starting or ending.</summary>
    private void OnLiveChanged(object? sender, ServiceEvent change)
    {
        switch (change.EventCase)
        {
            case ServiceEvent.EventOneofCase.PlanCreated:
            case ServiceEvent.EventOneofCase.PlanChanged:
            case ServiceEvent.EventOneofCase.PlanPaused:
            case ServiceEvent.EventOneofCase.PlanResumed:
            case ServiceEvent.EventOneofCase.PlanWaitingChanged:
                var plan = _session.Live.Plans.GetValueOrDefault(PlanIdOf(change));
                if (plan is not null && !_deletedHere.Contains(plan.Id))
                {
                    Upsert(Item(plan, LastBackupOf(plan)));
                }

                break;
            case ServiceEvent.EventOneofCase.PlanDeleted:
                _deletedHere.Remove(change.PlanDeleted.PlanId);
                if (Plans.FirstOrDefault(p => p.Id == change.PlanDeleted.PlanId) is { } deleted)
                {
                    Plans.Remove(deleted);
                }

                if (RecentRunsPlan?.Id == change.PlanDeleted.PlanId)
                {
                    CloseRecentRuns();
                }

                break;
            case ServiceEvent.EventOneofCase.RunStarted when IsPlanBackup(change.RunStarted):
                if (Plans.FirstOrDefault(p => p.Id == change.RunStarted.PlanId) is { } starting)
                {
                    Replace(Item(starting.Info, change.RunStarted));
                }

                break;
            case ServiceEvent.EventOneofCase.RunEnded when IsPlanBackup(change.RunEnded) && change.RunEnded.Status != RunStatus.Skipped:
                // Its plan_changed (with the new last run) follows; show the result already.
                if (Plans.FirstOrDefault(p => p.Id == change.RunEnded.PlanId) is { } ending)
                {
                    Replace(Item(ending.Info, change.RunEnded));
                }

                break;
            case ServiceEvent.EventOneofCase.InitialState when Plans.Count > 0:
                // Connected again: the feed's initial state is the service's state now.
                _deletedHere.Clear();
                Plans.ReplaceWith([.. _session.Live.Plans.Values
                    .OrderBy(p => p.Definition.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(p => Item(p, LastBackupOf(p)))]);
                break;
        }
    }

    private static string PlanIdOf(ServiceEvent change) => change.EventCase switch
    {
        ServiceEvent.EventOneofCase.PlanCreated => change.PlanCreated.Id,
        ServiceEvent.EventOneofCase.PlanChanged => change.PlanChanged.Id,
        ServiceEvent.EventOneofCase.PlanPaused => change.PlanPaused.Id,
        ServiceEvent.EventOneofCase.PlanResumed => change.PlanResumed.Id,
        _ => change.PlanWaitingChanged.Id,
    };

    private static bool IsPlanBackup(RunInfo run) => run.Kind == RunKind.Backup && run.PlanId.Length > 0;

    /// <summary>Shows <paramref name="item"/> in place of the plan's row, or adds it in name order.</summary>
    private void Upsert(PlanItem item)
    {
        if (Plans.Any(p => p.Id == item.Id))
        {
            Replace(item);
            return;
        }

        var at = 0;
        while (at < Plans.Count && StringComparer.CurrentCultureIgnoreCase.Compare(Plans[at].Name, item.Name) <= 0)
        {
            at++;
        }

        Plans.Insert(at, item);
    }

    private void Replace(PlanItem item)
    {
        for (var i = 0; i < Plans.Count; i++)
        {
            if (Plans[i].Id == item.Id)
            {
                Plans[i] = item;
            }
        }
    }

    private PlanItem Item(PlanInfo plan, RunInfo? lastBackup) => new(plan, lastBackup, ShowsOwners, _strings, this);

    /// <summary>The plan's backup in progress, else its latest ended backup; <see langword="null"/> when it never ran.</summary>
    private RunInfo? LastBackupOf(PlanInfo plan) =>
        _session.Live.ActiveRuns.Values.FirstOrDefault(run => run.Run.Kind == RunKind.Backup && run.Run.PlanId == plan.Id)?.Run ?? plan.LastRun;

    private Contracts.Plans.PlansClient PlansClient() => new(_session.Channel);

    private Contracts.Runs.RunsClient RunsClient() => new(_session.Channel);
}

/// <summary>What the Plans screen's side panel shows (<see cref="PlansViewModel.SidePanel"/>).</summary>
public enum PlansSidePanel
{
    /// <summary>Nothing: the list takes the whole width.</summary>
    None,

    /// <summary>The create/edit form.</summary>
    Editor,

    /// <summary>A plan's recent runs.</summary>
    RecentRuns,
}
