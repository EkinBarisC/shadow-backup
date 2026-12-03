using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// Plans: everything <c>plan create/list/show/edit/pause/resume/delete/run</c> does. The list shows each plan's status,
/// last result and next run; a standard user sees their own plans, an administrator every plan with its owner (the
/// service filters). The create/edit form is <see cref="Editor"/>; a plan's recent runs are <see cref="RecentRuns"/>.
/// </summary>
public sealed partial class PlansViewModel : ObservableObject
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly IPickers _pickers;

    // Each refresh starts a new generation; replies of older ones are dropped.
    private int _generation;

    public PlansViewModel(ServiceSession session, IStrings strings, IPickers pickers)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(pickers);
        _session = session;
        _strings = strings;
        _pickers = pickers;
        _session.PropertyChanged += OnSessionChanged;
    }

    /// <summary>The plans the user may see, by name.</summary>
    public ObservableCollection<PlanItem> Plans { get; } = [];

    /// <summary>Whether the list shows owners (the user is an administrator, so sees every account's plans).</summary>
    public bool ShowsOwners => _session.Status?.CallerIsAdministrator == true;

    /// <summary>Why the last action failed; empty when it did not.</summary>
    [ObservableProperty]
    public partial string ErrorMessage { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    /// <summary>The create/edit form when open; <see langword="null"/> otherwise.</summary>
    [ObservableProperty]
    public partial PlanEditorViewModel? Editor { get; private set; }

    /// <summary>The plan whose deletion waits for the user's confirmation; <see langword="null"/> when none does.</summary>
    [ObservableProperty]
    public partial PlanItem? PendingDelete { get; private set; }

    /// <summary>What deleting <see cref="PendingDelete"/> does (its snapshots stay in the repository), to confirm.</summary>
    [ObservableProperty]
    public partial string DeleteConfirmation { get; private set; } = string.Empty;

    /// <summary>The plan whose recent runs are shown; <see langword="null"/> when none is.</summary>
    [ObservableProperty]
    public partial PlanItem? RecentRunsPlan { get; private set; }

    /// <summary>The recent runs of <see cref="RecentRunsPlan"/>, newest first.</summary>
    public ObservableCollection<RunRow> RecentRuns { get; } = [];

    /// <summary>How many runs <see cref="RecentRuns"/> shows.</summary>
    public int RecentRunCount { get; set; } = 20;

    /// <summary>Loads the plans again, with each one's latest backup.</summary>
    public async Task RefreshAsync()
    {
        var generation = ++_generation;
        IsLoading = true;
        try
        {
            var reply = await PlansClient().ListAsync(new ListPlansRequest()).ResponseAsync.ConfigureAwait(true);
            var items = new List<PlanItem>();
            foreach (var plan in reply.Plans)
            {
                items.Add(Item(plan, await LastBackupAsync(plan.Id).ConfigureAwait(true)));
            }

            if (generation == _generation)
            {
                Plans.ReplaceWith(items);
                OnPropertyChanged(nameof(ShowsOwners));
                ErrorMessage = string.Empty;
            }
        }
        catch (RpcException ex) when (generation == _generation)
        {
            ErrorMessage = ex.Status.Detail;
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
    public Task NewPlanAsync() => OpenEditorAsync(new PlanEditorViewModel(_session, _strings, _pickers, existing: null));

    /// <summary>Opens the form on <paramref name="plan"/> as the service has it now.</summary>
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
            ErrorMessage = ex.Status.Detail;
        }
    }

    /// <summary>Closes the form without saving.</summary>
    public void CloseEditor() => Editor = null;

    /// <summary>Saves the form; once the service saved the plan the form closes and the list shows it.</summary>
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

    public Task PauseAsync(PlanItem plan) => ActAsync(plan, async client => (await client.PauseAsync(new PausePlanRequest { Plan = plan.Id }).ResponseAsync.ConfigureAwait(true)).Plan);

    public Task ResumeAsync(PlanItem plan) => ActAsync(plan, async client => (await client.ResumeAsync(new ResumePlanRequest { Plan = plan.Id }).ResponseAsync.ConfigureAwait(true)).Plan);

    /// <summary>"Back up now": starts a backup of <paramref name="plan"/> and returns once it has started (it goes on in the service).</summary>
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
            ErrorMessage = ex.Status.Detail;
        }
    }

    /// <summary>Asks to delete <paramref name="plan"/>: <see cref="DeleteConfirmation"/> explains what it does.</summary>
    public void RequestDelete(PlanItem plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        PendingDelete = plan;
        DeleteConfirmation = _strings.Format("Plans_DeleteConfirmation", plan.Name, plan.Repository);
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
            ErrorMessage = ex.Status.Detail;
        }
    }

    /// <summary>Shows <paramref name="plan"/>'s recent runs (Activity's plan filter).</summary>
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
            ErrorMessage = ex.Status.Detail;
        }
    }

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
            Replace(Item(changed, plan.LastBackup));
        }
        catch (RpcException ex)
        {
            ErrorMessage = ex.Status.Detail;
        }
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

    private PlanItem Item(PlanInfo plan, RunInfo? lastBackup) => new(plan, lastBackup, ShowsOwners, _strings);

    /// <summary>The plan's latest backup run, from run history; <see langword="null"/> when it never ran.</summary>
    private async Task<RunInfo?> LastBackupAsync(string planId)
    {
        var request = new ListRunsRequest { Plan = planId, Limit = 1 };
        request.Kinds.Add(RunKind.Backup);
        var reply = await RunsClient().ListAsync(request).ResponseAsync.ConfigureAwait(true);
        return reply.Runs.FirstOrDefault();
    }

    private Contracts.Plans.PlansClient PlansClient() => new(_session.Channel);

    private Contracts.Runs.RunsClient RunsClient() => new(_session.Channel);
}
