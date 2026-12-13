using System.ComponentModel;

using CommunityToolkit.Mvvm.Input;

using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// The file-history half of the Restore screen: show a file's versions (from the tree or a search result), restore a
/// chosen version with the screen's restore options, or open a past version in its default app.
/// </summary>
public sealed partial class RestoreViewModel
{
    /// <summary>The history last shown.</summary>
    public FileHistory History { get; private set; } = null!;

    /// <summary>Where "open a past version" puts its copies: a folder of the user's own temp folder.</summary>
    internal static string VersionsFolder => Path.Combine(Path.GetTempPath(), "ShadowBackup", "Versions");

    /// <summary>Shows the history of the file at <paramref name="path"/> (a path inside the snapshots) in the selected repository.</summary>
    public Task ShowHistoryAsync(string path) =>
        SelectedRepository is { } repository ? History.ShowAsync(repository.Id, path) : Task.CompletedTask;

    private void InitializeHistory()
    {
        History = new FileHistory(_session, _strings, _time);
        Tree.PropertyChanged += OnTreeFocusChanged;
    }

    /// <summary>Shows the history of a file row (the focused row when none is given).</summary>
    [RelayCommand(CanExecute = nameof(HasHistory))]
    private Task ShowHistory(TreeRow? row) =>
        (row ?? Tree.FocusedRow) is { } file && HasHistory(file) ? ShowHistoryAsync(file.Path) : Task.CompletedTask;

    private bool HasHistory(TreeRow? row) => (row ?? Tree.FocusedRow) is { IsMore: false, Type: SnapshotEntryType.File };

    /// <summary>
    /// Restores <paramref name="version"/> (the selected version when none is given), read from the newest snapshot that
    /// holds it, with the screen's options: the original location or the target folder, and the conflict policy.
    /// </summary>
    [RelayCommand]
    private async Task RestoreVersionAsync(FileVersionItem? version)
    {
        if ((version ?? History.SelectedVersion) is not { } chosen || History.Repository is not { } repository || IsRestoring)
        {
            return;
        }

        if (!RestoreToOriginalLocation && string.IsNullOrWhiteSpace(TargetFolder))
        {
            return;
        }

        var from = chosen.Newest;
        await RestorePathsAsync(
            repository, from.Id, from.Sources, [from.Path], RestoreToOriginalLocation ? null : TargetFolder, OptionsWith(SelectedConflict.Policy)).ConfigureAwait(true);
    }

    /// <summary>
    /// Opens <paramref name="version"/> (the selected version when none is given) in its default app without touching
    /// the current file: it is restored, as the user, into a folder of their temp folder (one per snapshot, replaced
    /// each time), then opened.
    /// </summary>
    [RelayCommand]
    private async Task OpenVersionAsync(FileVersionItem? version)
    {
        if ((version ?? History.SelectedVersion) is not { } chosen || History.Repository is not { } repository || IsRestoring)
        {
            return;
        }

        var from = chosen.Newest;
        var folder = Path.Combine(VersionsFolder, from.Id[..16]);
        if (await RestorePathsAsync(repository, from.Id, from.Sources, [from.Path], folder, OptionsWith(RestoreConflictPolicy.Overwrite)).ConfigureAwait(true))
        {
            // A copy in the temp folder is not a restore to report.
            HasResult = false;
            _launcher.OpenWithDefaultApp(Path.Combine(folder, from.Path));
        }
    }

    private void OnTreeFocusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SnapshotTree.FocusedRow))
        {
            ShowHistoryCommand.NotifyCanExecuteChanged();
        }
    }
}
