using System.ComponentModel;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Grpc.Core;

using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>A conflict policy as the user picks it.</summary>
public sealed record ConflictChoice(RestoreConflictPolicy Policy, string Text)
{
    public override string ToString() => Text;
}

/// <summary>The restore half of the Restore screen: where to, what on conflicts, progress and the summary.</summary>
public sealed partial class RestoreViewModel
{
    private readonly IPickers _pickers;
    private readonly ILauncher _launcher;
    private string? _runId;

    /// <summary>Keep both (the default), skip, overwrite.</summary>
    public IReadOnlyList<ConflictChoice> ConflictChoices { get; }

    /// <summary>What happens to a file that already exists where it is restored.</summary>
    [ObservableProperty]
    public partial ConflictChoice SelectedConflict { get; set; }

    /// <summary>Restore each item where it was backed up from; otherwise into <see cref="TargetFolder"/>.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestoreCommand))]
    public partial bool RestoreToOriginalLocation { get; set; } = true;

    /// <summary>The folder to restore into when not to the original location.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestoreCommand))]
    public partial string TargetFolder { get; set; } = string.Empty;

    /// <summary>Whether the option to restore permissions (owner, group and DACL) is offered: administrators only (ADR 0008).</summary>
    [ObservableProperty]
    public partial bool CanRestoreSecurityDescriptors { get; private set; }

    /// <summary>Also restore the stored permissions. Always false for a standard user.</summary>
    [ObservableProperty]
    public partial bool RestoreSecurityDescriptors { get; set; }

    /// <summary>Whether a restore is running.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestoreCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelRestoreCommand))]
    public partial bool IsRestoring { get; private set; }

    /// <summary>How far the restore is, from 0 to 1 (by bytes).</summary>
    [ObservableProperty]
    public partial double Progress { get; private set; }

    /// <summary>The files done so far and the one being written.</summary>
    [ObservableProperty]
    public partial string ProgressText { get; private set; } = string.Empty;

    /// <summary>What the last restore did; empty before one ends.</summary>
    [ObservableProperty]
    public partial string Summary { get; private set; } = string.Empty;

    /// <summary>The folder "open folder" opens: where the last restore put the first item.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenRestoredFolderCommand))]
    public partial string? RestoredFolder { get; private set; }

    /// <summary>Lets the user pick the folder to restore into.</summary>
    [RelayCommand]
    private async Task PickTargetFolderAsync()
    {
        if (await _pickers.PickFolderAsync().ConfigureAwait(true) is { } folder)
        {
            TargetFolder = folder;
            RestoreToOriginalLocation = false;
        }
    }

    /// <summary>Restores what is checked in the tree from the selected snapshot.</summary>
    [RelayCommand(CanExecute = nameof(CanRestore))]
    private async Task RestoreAsync() =>
        await RestorePathsAsync(
            SelectedRepository!.Id,
            SelectedSnapshot!.Id,
            SelectedSnapshot.Paths,
            Tree.CheckedPaths,
            RestoreToOriginalLocation ? null : TargetFolder,
            SelectedConflict.Policy).ConfigureAwait(true);

    /// <summary>
    /// Restores <paramref name="paths"/> of snapshot <paramref name="snapshot"/> (whose sources are
    /// <paramref name="sources"/>) into <paramref name="target"/>, or where each was backed up from when it is
    /// <see langword="null"/>; shows progress, then the summary or the error. Whether every run succeeded.
    /// </summary>
    private async Task<bool> RestorePathsAsync(
        string repository, string snapshot, IReadOnlyList<string> sources, IReadOnlyList<string> paths, string? target, RestoreConflictPolicy conflicts)
    {
        Error = string.Empty;
        Summary = string.Empty;
        RestoredFolder = null;
        Progress = 0;
        ProgressText = string.Empty;

        List<(string Target, List<string> Paths)> restores;
        if (target is null)
        {
            restores = [];
            foreach (var path in paths)
            {
                var top = path.Split('\\')[0];
                if (OriginalParent(sources, top) is not { } parent)
                {
                    Error = _strings.Format("Restore_NoOriginalLocation", top);
                    return false;
                }

                var group = restores.FindIndex(r => string.Equals(r.Target, parent, StringComparison.OrdinalIgnoreCase));
                if (group < 0)
                {
                    restores.Add((parent, [path]));
                }
                else
                {
                    restores[group].Paths.Add(path);
                }
            }
        }
        else
        {
            restores = [(target, [.. paths])];
        }

        IsRestoring = true;
        var summaries = new List<string>();
        try
        {
            foreach (var (into, group) in restores)
            {
                var ended = await RunRestoreAsync(repository, snapshot, into, group, conflicts).ConfigureAwait(true);
                if (ended is null)
                {
                    return false;
                }

                RestoredFolder ??= target is null ? Path.GetDirectoryName(Path.Combine(into, group[0])) : into;
                if (ended.Status is RunStatus.Failed or RunStatus.Interrupted)
                {
                    Error = _strings.Format("Restore_RunFailed", ServiceText.ErrorOf(_strings, ended));
                    return false;
                }

                if (ended.Status == RunStatus.Cancelled)
                {
                    summaries.Add(_strings.Text("Restore_Cancelled"));
                    return false;
                }

                summaries.Add(Describe(ended, into));
            }

            Progress = 1;
            return true;
        }
        finally
        {
            Summary = string.Join(" ", summaries);
            ProgressText = string.Empty;
            _runId = null;
            IsRestoring = false;
        }
    }

    private bool CanRestore() =>
        !IsRestoring && SelectedSnapshot is not null && SelectedRepository is not null && Tree.CheckedCount > 0 &&
        (RestoreToOriginalLocation || !string.IsNullOrWhiteSpace(TargetFolder));

    /// <summary>Asks the service to stop the restore in progress.</summary>
    [RelayCommand(CanExecute = nameof(IsRestoring))]
    private async Task CancelRestoreAsync()
    {
        if (_runId is { } id)
        {
            try
            {
                await new Contracts.Runs.RunsClient(_session.Channel).CancelAsync(new CancelRunRequest { RunId = id }).ConfigureAwait(true);
            }
            catch (RpcException ex)
            {
                Error = _strings.Format("Restore_RunFailed", ServiceText.Of(_strings, ex));
            }
        }
    }

    /// <summary>Opens the folder the last restore put the first item in.</summary>
    [RelayCommand(CanExecute = nameof(HasRestoredFolder))]
    private void OpenRestoredFolder()
    {
        if (RestoredFolder is { } folder)
        {
            _launcher.OpenWithDefaultApp(folder);
        }
    }

    private bool HasRestoredFolder() => RestoredFolder is not null;

    /// <summary>One restore run, its progress shown as it goes; the run as it ended, or null when the call failed.</summary>
    private async Task<RunInfo?> RunRestoreAsync(string repository, string snapshot, string target, List<string> paths, RestoreConflictPolicy conflicts)
    {
        var request = new StartRestoreRequest
        {
            Repository = repository,
            Snapshot = snapshot,
            Target = target,
            Paths = { paths },
            Conflicts = conflicts,
            RestoreSecurityDescriptors = CanRestoreSecurityDescriptors && RestoreSecurityDescriptors,
        };
        try
        {
            using var call = new Contracts.Runs.RunsClient(_session.Channel).Restore(request);
            RunInfo? ended = null;
            await foreach (var e in call.ResponseStream.ReadAllAsync().ConfigureAwait(true))
            {
                switch (e.EventCase)
                {
                    case RunEvent.EventOneofCase.Started:
                        _runId = e.Started.Id;
                        break;
                    case RunEvent.EventOneofCase.RestoreProgress:
                        var progress = e.RestoreProgress;
                        Progress = progress.BytesTotal > 0 ? (double)progress.BytesDone / progress.BytesTotal : 0;
                        ProgressText = _strings.Format("Restore_Progress", progress.FilesDone, progress.FilesTotal, progress.CurrentPath);
                        break;
                    case RunEvent.EventOneofCase.Ended:
                        ended = e.Ended;
                        break;
                }
            }

            return ended ?? throw new RpcException(new Status(StatusCode.Unavailable, _strings.Text("Restore_NoEnd")));
        }
        catch (RpcException ex)
        {
            Error = _strings.Format("Restore_RunFailed", ServiceText.Of(_strings, ex));
            return null;
        }
    }

    private string Describe(RunInfo run, string target)
    {
        var summary = run.RestoreSummary ?? new RestoreSummary();
        var parts = new List<string>
        {
            summary.Files == 1
                ? _strings.Format("Restore_Done_File", RestoreText.Size(_strings, summary.BytesWritten), target)
                : _strings.Format("Restore_Done_Files", summary.Files, RestoreText.Size(_strings, summary.BytesWritten), target),
        };
        if (summary.FilesSkipped > 0)
        {
            parts.Add(summary.FilesSkipped == 1 ? _strings.Text("Restore_Skipped_File") : _strings.Format("Restore_Skipped_Files", summary.FilesSkipped));
        }

        if (summary.FilesFailed > 0)
        {
            parts.Add(_strings.Format("Restore_Damaged", summary.FilesFailed));
        }

        if (run.WarningCount > 0)
        {
            parts.Add(_strings.Format("Restore_Warnings", run.WarningCount));
        }

        return string.Join(" ", parts);
    }

    /// <summary>
    /// The folder the source behind top-level entry <paramref name="name"/> was in: restoring into it puts the entry back
    /// where it was. <see langword="null"/> for a drive root, which has no folder above it.
    /// </summary>
    private static string? OriginalParent(IReadOnlyList<string> sources, string name)
    {
        foreach (var source in sources)
        {
            if (string.Equals(Path.GetFileName(source), name, StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetDirectoryName(source);
            }
        }

        return null;
    }

    partial void OnRestoreSecurityDescriptorsChanged(bool value)
    {
        if (value && !CanRestoreSecurityDescriptors)
        {
            RestoreSecurityDescriptors = false;
        }
    }

    private void UpdateRole()
    {
        CanRestoreSecurityDescriptors = _session.State == ServiceConnectionState.Connected && _session.Status?.CallerIsAdministrator == true;
        if (!CanRestoreSecurityDescriptors)
        {
            RestoreSecurityDescriptors = false;
        }
    }

    private void OnTreeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SnapshotTree.CheckedCount))
        {
            RestoreCommand.NotifyCanExecuteChanged();
        }
    }
}
