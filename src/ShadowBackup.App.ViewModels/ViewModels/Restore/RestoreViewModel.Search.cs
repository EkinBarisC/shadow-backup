namespace ShadowBackup.App.ViewModels;

/// <summary>The Restore screen's search across snapshots, and showing a search result in the browser.</summary>
public sealed partial class RestoreViewModel
{
    private RestoreSearch? _search;

    /// <summary>Search across snapshots; its results open here, in the timeline and the tree.</summary>
    public RestoreSearch Search => _search ??= new RestoreSearch(this, _session, _strings, _time, () => _plans);

    /// <summary>
    /// Shows <paramref name="path"/> in snapshot <paramref name="snapshotId"/> of repository <paramref name="repositoryId"/>:
    /// selects the repository (with every plan's snapshots) and the snapshot, then opens the folders down to the path
    /// in the tree and focuses it. False when the snapshot or the path is not there (any more).
    /// </summary>
    internal async Task<bool> ShowAsync(string repositoryId, string snapshotId, string path)
    {
        if (Repositories.FirstOrDefault(r => string.Equals(r.Id, repositoryId, StringComparison.OrdinalIgnoreCase)) is not { } repository)
        {
            return false;
        }

        _refreshing = true;
        try
        {
            SelectedRepository = repository;
            FillPlans();
            SelectedPlan = _allPlans;
        }
        finally
        {
            _refreshing = false;
        }

        await LoadTimelineAsync().ConfigureAwait(true);
        if (Timeline.SelectMany(day => day.Snapshots).FirstOrDefault(s => s.Id == snapshotId) is not { } snapshot)
        {
            return false;
        }

        SelectedSnapshot = snapshot;
        await Tree.ShowAsync(repository.Id, snapshotId).ConfigureAwait(true);
        return await Tree.RevealAsync(path).ConfigureAwait(true);
    }
}
