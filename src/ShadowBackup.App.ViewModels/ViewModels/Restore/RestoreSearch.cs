using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Google.Protobuf.WellKnownTypes;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// Search across snapshots on the Restore screen (<c>Snapshots.Search</c>): a name or a pattern with <c>*</c> and
/// <c>?</c>, optionally narrowed to a repository, a plan, a folder, dates and a type. Results are added as the service
/// streams them, one per path with the snapshots that hold it; opening one shows it in the browser at that snapshot.
/// </summary>
public sealed partial class RestoreSearch : ObservableObject
{
    private readonly RestoreViewModel _restore;
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly TimeProvider _time;
    private readonly Func<IReadOnlyList<PlanInfo>> _plans;
    private readonly SearchScopeChoice _allRepositories;
    private readonly SearchScopeChoice _allPlans;
    private CancellationTokenSource? _running;

    internal RestoreSearch(RestoreViewModel restore, ServiceSession session, IStrings strings, TimeProvider time, Func<IReadOnlyList<PlanInfo>> plans)
    {
        _restore = restore;
        _session = session;
        _strings = strings;
        _time = time;
        _plans = plans;
        _allRepositories = new SearchScopeChoice(null, strings.Text("Restore_Search_AllRepositories"));
        _allPlans = new SearchScopeChoice(null, strings.Text("Restore_Search_AllPlans"));
        TypeChoices =
        [
            new(SnapshotEntryType.Unspecified, strings.Text("Restore_Search_AnyType")),
            new(SnapshotEntryType.File, strings.Text("Restore_Search_Files")),
            new(SnapshotEntryType.Dir, strings.Text("Restore_Search_Folders")),
        ];
        SelectedType = TypeChoices[0];
        restore.Repositories.CollectionChanged += (_, _) => FillChoices();
        FillChoices();
    }

    /// <summary>"All repositories", then each registered repository.</summary>
    public ObservableCollection<SearchScopeChoice> RepositoryChoices { get; } = [];

    /// <summary>"All plans", then every plan.</summary>
    public ObservableCollection<SearchScopeChoice> PlanChoices { get; } = [];

    /// <summary>Any type, files or folders.</summary>
    public IReadOnlyList<EntryTypeChoice> TypeChoices { get; }

    /// <summary>The results so far, in the order they arrived.</summary>
    public ObservableCollection<SearchResult> Results { get; } = [];

    /// <summary>The name or pattern to look for.</summary>
    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial SearchScopeChoice? SelectedRepository { get; set; }

    [ObservableProperty]
    public partial SearchScopeChoice? SelectedPlan { get; set; }

    /// <summary>Only inside this folder of the snapshots (Documents\reports); empty for anywhere.</summary>
    [ObservableProperty]
    public partial string Folder { get; set; } = string.Empty;

    /// <summary>Only snapshots taken on or after this day.</summary>
    [ObservableProperty]
    public partial DateTimeOffset? From { get; set; }

    /// <summary>Only snapshots taken on or before this day.</summary>
    [ObservableProperty]
    public partial DateTimeOffset? To { get; set; }

    [ObservableProperty]
    public partial EntryTypeChoice SelectedType { get; set; }

    /// <summary>How many results have arrived; raised once per batch, so it moves while the search runs.</summary>
    [ObservableProperty]
    public partial int ResultCount { get; private set; }

    [ObservableProperty]
    public partial bool IsSearching { get; private set; }

    /// <summary>Some snapshot is not indexed yet, so the search read it from the repository (slower, never wrong).</summary>
    [ObservableProperty]
    public partial bool IndexBuilding { get; private set; }

    /// <summary>How many results, or that the search runs; empty before the first search.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>The repositories that could not be searched; empty when every one was.</summary>
    [ObservableProperty]
    public partial string Unavailable { get; private set; } = string.Empty;

    /// <summary>Why the search failed or a result could not be opened; empty otherwise.</summary>
    [ObservableProperty]
    public partial string Error { get; private set; } = string.Empty;

    /// <summary>Searches with the query and filters, replacing the results; a search still running is cancelled.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SearchAsync()
    {
        _running?.Cancel();
        using var running = new CancellationTokenSource();
        _running = running;
        Results.Clear();
        ResultCount = 0;
        IndexBuilding = false;
        Error = string.Empty;
        Unavailable = string.Empty;
        if (string.IsNullOrWhiteSpace(Query) || _session.State != ServiceConnectionState.Connected)
        {
            StatusText = string.Empty;
            IsSearching = false;
            return;
        }

        IsSearching = true;
        StatusText = _strings.Text("Restore_Search_Searching");
        var repositoryNames = _restore.Repositories.ToDictionary(r => r.Id, r => r.Title, StringComparer.OrdinalIgnoreCase);
        var request = new SearchSnapshotsRequest
        {
            Pattern = Query,
            Repository = SelectedRepository?.Id ?? string.Empty,
            Plan = SelectedPlan?.Id ?? string.Empty,
            Folder = Folder.Trim(),
            Type = SelectedType.Type,
            From = From is { } from ? Timestamp.FromDateTimeOffset(StartOfDay(from)) : null,
            To = To is { } to ? Timestamp.FromDateTimeOffset(StartOfDay(to).AddDays(1)) : null,
        };
        try
        {
            using var call = new Contracts.Snapshots.SnapshotsClient(_session.Channel).Search(request, cancellationToken: running.Token);
            while (await call.ResponseStream.MoveNext(running.Token).ConfigureAwait(true))
            {
                if (running.IsCancellationRequested)
                {
                    return;
                }

                var reply = call.ResponseStream.Current;
                IndexBuilding |= reply.IndexBuilding;
                Unavailable = reply.UnavailableRepositories.Count > 0
                    ? _strings.Format("Restore_Search_Unavailable", string.Join(", ", reply.UnavailableRepositories))
                    : string.Empty;
                foreach (var hit in reply.Hits)
                {
                    Results.Add(ToResult(hit, repositoryNames));
                }

                ResultCount = Results.Count;
            }
        }
        catch (RpcException) when (running.IsCancellationRequested)
        {
            return;
        }
        catch (OperationCanceledException) when (running.IsCancellationRequested)
        {
            return;
        }
        catch (RpcException ex)
        {
            Error = _strings.Format("Restore_Search_Failed", ServiceText.Of(_strings, ex));
        }
        finally
        {
            if (_running == running)
            {
                _running = null;
                IsSearching = false;
            }
        }

        StatusText = Results.Count switch
        {
            0 => _strings.Text("Restore_Search_NoResults"),
            1 => _strings.Text("Restore_Search_OneResult"),
            var count => _strings.Format("Restore_Search_Results", count),
        };
    }

    /// <summary>Stops the search that runs; the results so far stay.</summary>
    [RelayCommand]
    private void Cancel() => _running?.Cancel();

    /// <summary>Opens a result in the browser at the newest snapshot that holds it.</summary>
    [RelayCommand]
    private Task OpenAsync(SearchResult? result) => result is null ? Task.CompletedTask : OpenSnapshotAsync(result.Snapshots[0]);

    /// <summary>Opens a result in the browser at one snapshot that holds it, with its folder open and the result focused.</summary>
    [RelayCommand]
    private async Task OpenSnapshotAsync(SearchResultSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        Error = await _restore.ShowAsync(snapshot.RepositoryId, snapshot.Id, snapshot.Path).ConfigureAwait(true)
            ? string.Empty
            : _strings.Format("Restore_Search_OpenFailed", snapshot.Path);
    }

    private SearchResult ToResult(SearchHit hit, Dictionary<string, string> repositoryNames)
    {
        var zone = _time.LocalTimeZone;
        var separator = hit.Path.LastIndexOf('\\');
        var snapshots = hit.Occurrences
            .Reverse()
            .Select(o =>
            {
                var time = TimeZoneInfo.ConvertTime(o.Time.ToDateTimeOffset(), zone);
                return new SearchResultSnapshot(
                    hit.RepositoryId, hit.Path, o.SnapshotId, time, RestoreText.DateTime(time), o.HasSize ? RestoreText.Size(_strings, o.Size) : string.Empty);
            })
            .ToList();
        var summary = snapshots.Count == 1
            ? _strings.Format("Restore_Search_InOneSnapshot", snapshots[0].TimeText)
            : _strings.Format("Restore_Search_InSnapshots", snapshots.Count, snapshots[0].TimeText);
        return new SearchResult(
            hit.RepositoryId,
            repositoryNames.GetValueOrDefault(hit.RepositoryId, hit.RepositoryId),
            hit.Path,
            hit.Path[(separator + 1)..],
            separator < 0 ? string.Empty : hit.Path[..separator],
            hit.Type,
            snapshots,
            summary);
    }

    /// <summary>The start of <paramref name="date"/>'s day in the user's time zone.</summary>
    private DateTimeOffset StartOfDay(DateTimeOffset date)
    {
        var day = date.Date;
        return new DateTimeOffset(day, _time.LocalTimeZone.GetUtcOffset(day));
    }

    private void FillChoices()
    {
        var repository = SelectedRepository?.Id;
        var plan = SelectedPlan?.Id;
        RepositoryChoices.Clear();
        RepositoryChoices.Add(_allRepositories);
        foreach (var choice in _restore.Repositories)
        {
            RepositoryChoices.Add(new SearchScopeChoice(choice.Id, choice.Title));
        }

        PlanChoices.Clear();
        PlanChoices.Add(_allPlans);
        foreach (var info in _plans().OrderBy(p => p.Definition.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            PlanChoices.Add(new SearchScopeChoice(info.Id, info.Definition.Name));
        }

        SelectedRepository = RepositoryChoices.FirstOrDefault(c => c.Id is not null && c.Id == repository) ?? _allRepositories;
        SelectedPlan = PlanChoices.FirstOrDefault(c => c.Id is not null && c.Id == plan) ?? _allPlans;
    }
}

/// <summary>A repository or plan to narrow a search to; <see cref="Id"/> is <see langword="null"/> for all of them.</summary>
public sealed record SearchScopeChoice(string? Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>An entry type to narrow a search to; <see cref="SnapshotEntryType.Unspecified"/> for any.</summary>
public sealed record EntryTypeChoice(SnapshotEntryType Type, string Name)
{
    public override string ToString() => Name;
}

/// <summary>One search result: a path of one repository and the snapshots that hold it, newest first.</summary>
/// <param name="RepositoryId">The repository's ID.</param>
/// <param name="RepositoryName">The repository's name.</param>
/// <param name="Path">The path inside the snapshots.</param>
/// <param name="Name">Its last segment.</param>
/// <param name="Folder">The folder holding it; empty at the top level.</param>
/// <param name="Type">File, folder or link (as in the newest snapshot).</param>
/// <param name="Snapshots">The snapshots that hold it, newest first.</param>
/// <param name="SnapshotsText">How many snapshots hold it and the newest one's time, as shown.</param>
public sealed record SearchResult(
    string RepositoryId,
    string RepositoryName,
    string Path,
    string Name,
    string Folder,
    SnapshotEntryType Type,
    IReadOnlyList<SearchResultSnapshot> Snapshots,
    string SnapshotsText)
{
    public bool IsFolder => Type == SnapshotEntryType.Dir;
}

/// <summary>A snapshot that holds a search result.</summary>
/// <param name="RepositoryId">The repository's ID.</param>
/// <param name="Path">The result's path inside the snapshot.</param>
/// <param name="Id">The snapshot's full ID.</param>
/// <param name="Time">When it was taken, in the user's time zone.</param>
/// <param name="TimeText">The date and time, as shown.</param>
/// <param name="SizeText">The file's size there, as shown; empty for folders and links.</param>
public sealed record SearchResultSnapshot(string RepositoryId, string Path, string Id, DateTimeOffset Time, string TimeText, string SizeText)
{
    public override string ToString() => SizeText.Length > 0 ? $"{TimeText}, {SizeText}" : TimeText;
}
