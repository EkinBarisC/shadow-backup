using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;


using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>One choice of a filter: what it filters on, and its title.</summary>
public sealed record Choice<T>(T Value, string Title);

/// <summary>
/// Activity: the run history, newest first, filtered by plan, repository, kind, outcome and date, and loaded a page at a
/// time as the list scrolls; and a run's details. A standard user sees only their own runs (the service filters). Once
/// loaded, the list follows the service's event feed: a run that starts and matches the filters shows as Running, and a
/// run that ends replaces its row (or shows, when it matches).
/// </summary>
public sealed partial class ActivityViewModel : ObservableObject, IDisposable
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly IClipboard _clipboard;
    private readonly IPickers _saveFilePicker;

    // Each load of the first page starts a new generation; replies of older ones are dropped.
    private int _generation;
    private bool _suspendReload;
    private string _nextPageToken = string.Empty;
    private Task? _loadingMore;
    private bool _loaded;

    public ActivityViewModel(ServiceSession session, IStrings strings, IClipboard clipboard, IPickers saveFilePicker)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        _session = session;
        _strings = strings;
        _clipboard = clipboard;
        _saveFilePicker = saveFilePicker;
        PlanChoices = [new Choice<string>(string.Empty, strings.Text("Activity_AllPlans"))];
        RepositoryChoices = [new Choice<string>(string.Empty, strings.Text("Activity_AllRepositories"))];
        KindChoices =
        [
            new Choice<RunKind>(RunKind.Unspecified, strings.Text("Activity_AllKinds")),
            .. System.Enum.GetValues<RunKind>().Where(kind => kind != RunKind.Unspecified).Select(kind => new Choice<RunKind>(kind, RunText.Kind(strings, kind))),
        ];
        OutcomeChoices =
        [
            new Choice<RunStatus>(RunStatus.Unspecified, strings.Text("Activity_AllOutcomes")),
            .. System.Enum.GetValues<RunStatus>().Where(status => status != RunStatus.Unspecified).Select(status => new Choice<RunStatus>(status, RunText.Outcome(strings, status))),
        ];
        _suspendReload = true;
        SelectedPlan = PlanChoices[0];
        SelectedRepository = RepositoryChoices[0];
        SelectedKind = KindChoices[0];
        SelectedOutcome = OutcomeChoices[0];
        _suspendReload = false;
        _session.Live.Changed += OnLiveChanged;
    }

    /// <summary>Stops following the session: the window that showed this ViewModel was replaced (a language switch) or closed.</summary>
    public void Dispose()
    {
        _session.Live.Changed -= OnLiveChanged;
        CloseDetails();
    }

    /// <summary>The runs loaded so far, newest first.</summary>
    public ObservableCollection<RunRow> Runs { get; } = [];

    /// <summary>"All plans", then the plans the user may see, by name.</summary>
    public ObservableCollection<Choice<string>> PlanChoices { get; }

    /// <summary>"All repositories", then the registered repositories, by name.</summary>
    public ObservableCollection<Choice<string>> RepositoryChoices { get; }

    public IReadOnlyList<Choice<RunKind>> KindChoices { get; }

    public IReadOnlyList<Choice<RunStatus>> OutcomeChoices { get; }

    [ObservableProperty]
    public partial Choice<string> SelectedPlan { get; set; }

    [ObservableProperty]
    public partial Choice<string> SelectedRepository { get; set; }

    [ObservableProperty]
    public partial Choice<RunKind> SelectedKind { get; set; }

    [ObservableProperty]
    public partial Choice<RunStatus> SelectedOutcome { get; set; }

    /// <summary>Only runs that started on or after this day (in the user's time zone); <see langword="null"/> for no bound.</summary>
    [ObservableProperty]
    public partial DateTimeOffset? FromDate { get; set; }

    /// <summary>Only runs that started on or before this day (in the user's time zone); <see langword="null"/> for no bound.</summary>
    [ObservableProperty]
    public partial DateTimeOffset? ToDate { get; set; }

    /// <summary>Why the history could not be read; empty when it could.</summary>
    [ObservableProperty]
    public partial string ErrorMessage { get; private set; } = string.Empty;

    /// <summary>Sets every filter back to "all" and loads the history again.</summary>
    public void ClearFilters()
    {
        _suspendReload = true;
        try
        {
            SelectedPlan = PlanChoices[0];
            SelectedRepository = RepositoryChoices[0];
            SelectedKind = KindChoices[0];
            SelectedOutcome = OutcomeChoices[0];
            FromDate = null;
            ToDate = null;
        }
        finally
        {
            _suspendReload = false;
        }

        _ = RefreshAsync();
    }

    /// <summary>The run whose details are open; <see langword="null"/> when none is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDetailsOpen))]
    public partial RunDetailsViewModel? Details { get; private set; }

    /// <summary>Whether a run's details show: their panel takes room only then.</summary>
    public bool IsDetailsOpen => Details is not null;

    /// <summary>Opens the details of run <paramref name="runId"/> (an ID, or the start of one), from the list or a notification.</summary>
    public async Task OpenRunAsync(string runId)
    {
        CloseDetails();
        var details = new RunDetailsViewModel(_session, _strings, _clipboard, _saveFilePicker, runId);
        details.Ended += OnRunEnded;
        Details = details;
        await details.LoadAsync().ConfigureAwait(true);
    }

    /// <summary>Closes the details and stops watching the run (it goes on in the service).</summary>
    public void CloseDetails()
    {
        if (Details is { } details)
        {
            details.Ended -= OnRunEnded;
            details.Dispose();
            Details = null;
        }
    }

    /// <summary>A run the details followed ended: its row shows how.</summary>
    private void OnRunEnded(object? sender, RunRow ended)
    {
        for (var i = 0; i < Runs.Count; i++)
        {
            if (Runs[i].Id == ended.Id)
            {
                Runs[i] = ended;
            }
        }
    }

    /// <summary>How many runs one page holds.</summary>
    public int PageSize { get; set; } = 50;

    /// <summary>Whether older runs are left to load (<see cref="LoadMoreAsync"/>).</summary>
    [ObservableProperty]
    public partial bool HasMoreRuns { get; private set; }

    /// <summary>Whether a page is loading.</summary>
    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    /// <summary>Loads the filter choices and the history again from its newest run.</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        var generation = ++_generation;
        _nextPageToken = string.Empty;
        _loadingMore = null;
        IsLoading = true;
        try
        {
            await LoadChoicesAsync().ConfigureAwait(true);
            var reply = await ListAsync(string.Empty).ConfigureAwait(true);
            if (generation != _generation)
            {
                return;
            }

            Runs.Clear();
            Show(reply);
            ErrorMessage = string.Empty;
            _loaded = true;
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

    /// <summary>
    /// Loads the next page of older runs, as the list scrolls to its end. Asked again while it loads, it waits for the
    /// same page rather than loading another.
    /// </summary>
    public Task LoadMoreAsync()
    {
        if (_loadingMore is { IsCompleted: false } loading)
        {
            return loading;
        }

        if (!HasMoreRuns || IsLoading)
        {
            return Task.CompletedTask;
        }

        return _loadingMore = LoadNextPageAsync(_generation, _nextPageToken);
    }

    private async Task LoadNextPageAsync(int generation, string pageToken)
    {
        IsLoading = true;
        try
        {
            var reply = await ListAsync(pageToken).ConfigureAwait(true);
            if (generation == _generation)
            {
                Show(reply);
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

    /// <summary>A run started or ended: its row shows it, when the history is loaded and the run matches the filters.</summary>
    private void OnLiveChanged(object? sender, ServiceEvent e)
    {
        var run = e.EventCase switch
        {
            ServiceEvent.EventOneofCase.RunStarted => e.RunStarted,
            ServiceEvent.EventOneofCase.RunEnded => e.RunEnded,
            _ => null,
        };
        if (run is null || !_loaded || IsLoading)
        {
            return;
        }

        var row = new RunRow(run, _strings, DateTimeOffset.UtcNow);
        for (var i = 0; i < Runs.Count; i++)
        {
            if (Runs[i].Id == run.Id)
            {
                // Its row shows it as it is now; it stays while the filters still match, as other rows do until a refresh.
                Runs[i] = row;
                return;
            }
        }

        if (!Matches(run))
        {
            return;
        }

        // Newest first: before the first row that started earlier. A run older than every loaded row comes with its page.
        var at = 0;
        while (at < Runs.Count && IsNewerOrSame(Runs[at].Info, run))
        {
            at++;
        }

        if (at < Runs.Count || !HasMoreRuns)
        {
            Runs.Insert(at, row);
        }
    }

    private static bool IsNewerOrSame(RunInfo shown, RunInfo run)
    {
        var order = shown.StartedAt.CompareTo(run.StartedAt);
        return order > 0 || (order == 0 && string.CompareOrdinal(shown.Id, run.Id) > 0);
    }

    /// <summary>Whether <paramref name="run"/> matches the filters as the service applies them.</summary>
    private bool Matches(RunInfo run)
    {
        var request = Request();
        return (request.Plan.Length == 0 || request.Plan == run.PlanId)
            && (request.Repository.Length == 0 || request.Repository == run.RepositoryId)
            && (request.Kinds.Count == 0 || request.Kinds.Contains(run.Kind))
            && (request.Outcomes.Count == 0 || request.Outcomes.Contains(run.Status))
            && (request.From is null || run.StartedAt >= request.From)
            && (request.To is null || run.StartedAt < request.To);
    }

    private async Task<ListRunsReply> ListAsync(string pageToken)
    {
        var request = Request();
        request.Limit = (uint)Math.Max(1, PageSize);
        request.PageToken = pageToken;
        return await new Contracts.Runs.RunsClient(_session.Channel).ListAsync(request).ResponseAsync.ConfigureAwait(true);
    }

    private void Show(ListRunsReply reply)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var run in reply.Runs)
        {
            Runs.Add(new RunRow(run, _strings, now));
        }

        _nextPageToken = reply.NextPageToken;
        HasMoreRuns = reply.NextPageToken.Length > 0;
    }

    partial void OnSelectedPlanChanged(Choice<string> value) => FilterChanged();

    partial void OnSelectedRepositoryChanged(Choice<string> value) => FilterChanged();

    partial void OnSelectedKindChanged(Choice<RunKind> value) => FilterChanged();

    partial void OnSelectedOutcomeChanged(Choice<RunStatus> value) => FilterChanged();

    partial void OnFromDateChanged(DateTimeOffset? value) => FilterChanged();

    partial void OnToDateChanged(DateTimeOffset? value) => FilterChanged();

    private void FilterChanged()
    {
        if (!_suspendReload)
        {
            _ = RefreshAsync();
        }
    }

    /// <summary>The list request for the filters as they are now.</summary>
    private ListRunsRequest Request()
    {
        var request = new ListRunsRequest
        {
            Plan = SelectedPlan?.Value ?? string.Empty,
            Repository = SelectedRepository?.Value ?? string.Empty,
        };
        if (SelectedKind is { Value: not RunKind.Unspecified } kind)
        {
            request.Kinds.Add(kind.Value);
        }

        if (SelectedOutcome is { Value: not RunStatus.Unspecified } outcome)
        {
            request.Outcomes.Add(outcome.Value);
        }

        // Whole days in the user's time zone: from the start of FromDate to the start of the day after ToDate.
        if (FromDate is { } from)
        {
            request.From = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(StartOfLocalDay(from));
        }

        if (ToDate is { } to)
        {
            request.To = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(StartOfLocalDay(to).AddDays(1));
        }

        return request;
    }

    private static DateTimeOffset StartOfLocalDay(DateTimeOffset day)
    {
        var date = DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified);
        return new DateTimeOffset(date, TimeZoneInfo.Local.GetUtcOffset(date));
    }

    /// <summary>Refreshes the plan and repository choices, keeping the selected ones.</summary>
    private async Task LoadChoicesAsync()
    {
        var plans = await new Contracts.Plans.PlansClient(_session.Channel).ListAsync(new ListPlansRequest()).ResponseAsync.ConfigureAwait(true);
        var repositories = await new Repositories.RepositoriesClient(_session.Channel).ListAsync(new ListRepositoriesRequest()).ResponseAsync.ConfigureAwait(true);
        _suspendReload = true;
        try
        {
            Replace(PlanChoices, plans.Plans.Select(p => new Choice<string>(p.Id, p.Definition.Name)), SelectedPlan, choice => SelectedPlan = choice);
            Replace(RepositoryChoices, repositories.Repositories.Select(r => new Choice<string>(r.Id, r.Name)), SelectedRepository, choice => SelectedRepository = choice);
        }
        finally
        {
            _suspendReload = false;
        }
    }

    private static void Replace(ObservableCollection<Choice<string>> choices, IEnumerable<Choice<string>> loaded, Choice<string> selected, Action<Choice<string>> select)
    {
        var all = choices[0];
        var sorted = loaded.OrderBy(choice => choice.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (choices.Skip(1).SequenceEqual(sorted))
        {
            return;
        }

        while (choices.Count > 1)
        {
            choices.RemoveAt(choices.Count - 1);
        }

        foreach (var choice in sorted)
        {
            choices.Add(choice);
        }

        select(choices.FirstOrDefault(choice => choice.Value == selected.Value) ?? all);
    }
}
