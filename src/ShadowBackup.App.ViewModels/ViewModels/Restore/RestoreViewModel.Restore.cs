using System.Collections.ObjectModel;
using System.ComponentModel;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Grpc.Core;

using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// The options of one restore, taken when it starts: Try again of a file it skipped restores with these, not with what
/// the screen shows by then.
/// </summary>
internal sealed record RestoreOptions(RestoreConflictPolicy Conflicts, bool SecurityDescriptors);

/// <summary>A conflict policy as the user picks it.</summary>
public sealed record ConflictChoice(RestoreConflictPolicy Policy, string Text)
{
    public override string ToString() => Text;
}

/// <summary>The restore half of the Restore screen: where to, what on conflicts, progress and the summary.</summary>
public sealed partial class RestoreViewModel
{
    /// <summary>The warnings of a file the restore did not write, which Try again can retry.</summary>
    private static readonly HashSet<string> SkipCodes =
        [ServiceMessageCodes.NotRestored, ServiceMessageCodes.FileInTheWay, ServiceMessageCodes.FolderInTheWay, ServiceMessageCodes.FileInUse];

    /// <summary>How often the time left is worked out again while nothing new arrives (a stall makes it longer).</summary>
    private static readonly TimeSpan TimeLeftInterval = TimeSpan.FromSeconds(2);

    private readonly IPickers _pickers;
    private readonly ILauncher _launcher;
    private string? _runId;
    private TimeLeft? _timeLeft;
    private ITimer? _timeLeftTick;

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
    [NotifyPropertyChangedFor(nameof(IsBrowsing))]
    public partial bool IsRestoring { get; private set; }

    /// <summary>Whether the screen shows the snapshots to pick from: not while a restore runs or its result is shown.</summary>
    public bool IsBrowsing => !IsRestoring && !HasResult;

    /// <summary>How far the restore is, from 0 to 1 (by bytes).</summary>
    [ObservableProperty]
    public partial double Progress { get; private set; }

    /// <summary>The files done so far and the one being written.</summary>
    [ObservableProperty]
    public partial string ProgressText { get; private set; } = string.Empty;

    /// <summary>What the last restore did; empty before one ends.</summary>
    [ObservableProperty]
    public partial string Summary { get; private set; } = string.Empty;

    /// <summary>"Restoring 3 items" while a restore runs.</summary>
    [ObservableProperty]
    public partial string RestoringTitle { get; private set; } = string.Empty;

    /// <summary>Bytes and files done of the totals: "1.9 GB of 4.2 GB · 214 of 466 files".</summary>
    [ObservableProperty]
    public partial string ProgressDetail { get; private set; } = string.Empty;

    /// <summary>"about 12 minutes left" while a restore runs; empty until there is an estimate, and after it ends.</summary>
    [ObservableProperty]
    public partial string TimeLeftText { get; private set; } = string.Empty;

    /// <summary>The file being written, as the snapshot names it; empty between files.</summary>
    [ObservableProperty]
    public partial string CurrentFile { get; private set; } = string.Empty;

    /// <summary>Whether the restore in progress keeps both copies of a file that exists (and so shows the note saying so).</summary>
    [ObservableProperty]
    public partial bool IsKeepingBoth { get; private set; }

    /// <summary>The items of the restore in progress (or the last one), each with its state.</summary>
    public ObservableCollection<RestoreItem> Items { get; } = [];

    /// <summary>"2 done · 1 in progress · 3 queued".</summary>
    [ObservableProperty]
    public partial string ItemsSummary { get; private set; } = string.Empty;

    /// <summary>Whether a restore has ended and its result is shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBrowsing))]
    public partial bool HasResult { get; private set; }

    /// <summary>Files the last restore wrote, Try again included.</summary>
    [ObservableProperty]
    public partial long RestoredCount { get; private set; }

    /// <summary>Files the last restore did not write: left alone by the conflict policy, or damaged. In use is <see cref="InUseCount"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSkipped))]
    [NotifyPropertyChangedFor(nameof(HasNotRestored))]
    public partial long SkippedCount { get; private set; }

    public bool HasSkipped => SkippedCount > 0;

    /// <summary>Files the last restore did not write because another program had them open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotRestored))]
    [NotifyPropertyChangedFor(nameof(HasInUse))]
    public partial long InUseCount { get; private set; }

    public bool HasInUse => InUseCount > 0;

    /// <summary>Whether any file was not written, skipped or in use: the list with Try again is shown.</summary>
    public bool HasNotRestored => SkippedCount + InUseCount > 0;

    /// <summary>Files the last restore wrote alongside an existing file under a free name (<c>name (1).ext</c>); also in <see cref="RestoredCount"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeptBoth))]
    public partial long KeptBothCount { get; private set; }

    public bool HasKeptBoth => KeptBothCount > 0;

    /// <summary>What writing alongside means for the last restore: "2 files were already there, so ... name (1).ext"; empty when none.</summary>
    [ObservableProperty]
    public partial string KeptBothText { get; private set; } = string.Empty;

    /// <summary>"465 files restored, 1 skipped, 1 in use".</summary>
    [ObservableProperty]
    public partial string ResultHeadline { get; private set; } = string.Empty;

    /// <summary>The files the last restore could not write, each with why and Try again.</summary>
    public ObservableCollection<SkippedFile> SkippedFiles { get; } = [];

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
            OptionsWith(SelectedConflict.Policy)).ConfigureAwait(true);

    /// <summary>
    /// Restores <paramref name="paths"/> of snapshot <paramref name="snapshot"/> (whose sources are
    /// <paramref name="sources"/>) into <paramref name="target"/>, or where each was backed up from when it is
    /// <see langword="null"/>, with <paramref name="options"/>; shows progress, then the result or the error. Whether every file was restored.
    /// <paramref name="retrying"/> is the skipped file Try again restores: its result adds to the shown one.
    /// </summary>
    private async Task<bool> RestorePathsAsync(
        string repository,
        string snapshot,
        IReadOnlyList<string> sources,
        IReadOnlyList<string> paths,
        string? target,
        RestoreOptions options,
        SkippedFile? retrying = null)
    {
        Error = string.Empty;
        Summary = string.Empty;
        Progress = 0;
        ProgressText = string.Empty;
        ProgressDetail = string.Empty;
        CurrentFile = string.Empty;
        if (retrying is null)
        {
            RestoredFolder = null;
            HasResult = false;
            RestoredCount = 0;
            SkippedCount = 0;
            InUseCount = 0;
            KeptBothCount = 0;
            SkippedFiles.Clear();
            Items.Clear();
        }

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

        var items = restores.Select(r => r.Paths.Select(p => new RestoreItem(p, r.Target, _strings, _launcher)).ToList()).ToList();
        if (retrying is null)
        {
            foreach (var item in items.SelectMany(i => i))
            {
                Items.Add(item);
            }
        }
        else
        {
            SkippedFiles.Remove(retrying);
            if (retrying.InUse)
            {
                InUseCount--;
            }
            else
            {
                SkippedCount--;
            }
        }

        RestoringTitle = paths.Count == 1 ? _strings.Text("Restore_Restoring_One") : _strings.Format("Restore_Restoring", paths.Count);
        IsKeepingBoth = options.Conflicts == RestoreConflictPolicy.KeepBoth;
        UpdateItemsSummary();
        IsRestoring = true;
        var summaries = new List<string>();
        var allRestored = true;
        try
        {
            for (var i = 0; i < restores.Count; i++)
            {
                var (into, group) = restores[i];
                var skipped = new List<RunWarning>();
                var ended = await RunRestoreAsync(repository, snapshot, into, group, options, items[i], skipped).ConfigureAwait(true);
                if (ended is null)
                {
                    return false;
                }

                RestoredFolder ??= target is null ? Path.GetDirectoryName(Path.Combine(into, group[0])) : into;
                var partial = ended.Status == RunStatus.Failed && ended.ErrorCode == ServiceMessageCodes.RestoreDamagedFiles;
                if ((ended.Status is RunStatus.Failed or RunStatus.Interrupted) && !partial)
                {
                    Error = _strings.Format("Restore_RunFailed", ServiceText.ErrorOf(_strings, ended));
                    return false;
                }

                if (ended.Status == RunStatus.Cancelled)
                {
                    summaries.Add(_strings.Text("Restore_Cancelled"));
                    return false;
                }

                foreach (var item in items[i])
                {
                    item.State = RestoreItemState.Done;
                }

                var summary = ended.RestoreSummary ?? new RestoreSummary();
                RestoredCount += summary.Files;
                KeptBothCount += summary.FilesKeptBoth;
                // Not restored, each listed with Try again: left alone by the conflict policy or damaged (skipped), or in
                // use (which the summary does not count as skipped; each has its warning, and its own count).
                var inUse = skipped.Count(w => w.Code == ServiceMessageCodes.FileInUse);
                SkippedCount += summary.FilesSkipped + summary.FilesFailed;
                InUseCount += inUse;
                allRestored &= summary.FilesSkipped + summary.FilesFailed + inUse == 0;
                foreach (var warning in skipped)
                {
                    SkippedFiles.Add(new SkippedFile(warning.Path, into, ServiceText.Of(_strings, warning), repository, snapshot, options, TryAgainAsync)
                    {
                        InUse = warning.Code == ServiceMessageCodes.FileInUse,
                    });
                }

                summaries.Add(Describe(ended, into));
            }

            Progress = 1;
            return allRestored;
        }
        finally
        {
            Summary = string.Join(" ", summaries);
            ProgressText = string.Empty;
            CurrentFile = string.Empty;
            UpdateItemsSummary();
            ResultHeadline = Headline();
            KeptBothText = KeptBothCount switch
            {
                0 => string.Empty,
                1 => _strings.Text("Restore_KeptBoth_One"),
                _ => _strings.Format("Restore_KeptBoth_Many", KeptBothCount),
            };
            HasResult = true;
            _runId = null;
            IsRestoring = false;
        }
    }

    /// <summary>The options a restore that starts now takes: <paramref name="conflicts"/> and the permissions option shown.</summary>
    private RestoreOptions OptionsWith(RestoreConflictPolicy conflicts) =>
        new(conflicts, CanRestoreSecurityDescriptors && RestoreSecurityDescriptors);

    /// <summary>Try again for one skipped file: restores it alone, into where it was to go, with the options of its restore.</summary>
    private async Task TryAgainAsync(SkippedFile file)
    {
        if (IsRestoring)
        {
            return;
        }

        await RestorePathsAsync(file.Repository, file.Snapshot, [], [file.Path], file.Target, file.Options, file).ConfigureAwait(true);
    }

    private string Headline()
    {
        var restored = RestoredCount == 1 ? _strings.Text("Restore_Result_Restored_One") : _strings.Format("Restore_Result_Restored_Many", RestoredCount);
        if (SkippedCount > 0)
        {
            restored = _strings.Format("Restore_Result_AndSkipped", restored, SkippedCount);
        }

        return InUseCount > 0 ? _strings.Format("Restore_Result_AndInUse", restored, InUseCount) : restored;
    }

    private void UpdateItemsSummary() =>
        ItemsSummary = _strings.Format(
            "Restore_Items_Summary",
            Items.Count(i => i.IsDone),
            Items.Count(i => i.IsRunning),
            Items.Count(i => i.IsWaiting));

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

    /// <summary>"Restore other files": leaves the result for the snapshots.</summary>
    [RelayCommand]
    private void CloseResult() => HasResult = false;

    /// <summary>
    /// One restore run, its progress shown on <paramref name="items"/> as it goes, the files it did not write added to
    /// <paramref name="skipped"/>; the run as it ended, or null when the call failed.
    /// </summary>
    private async Task<RunInfo?> RunRestoreAsync(
        string repository, string snapshot, string target, List<string> paths, RestoreOptions options, List<RestoreItem> items, List<RunWarning> skipped)
    {
        var request = new StartRestoreRequest
        {
            Repository = repository,
            Snapshot = snapshot,
            Target = target,
            Paths = { paths },
            Conflicts = options.Conflicts,
            RestoreSecurityDescriptors = options.SecurityDescriptors,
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
                        StartTimeLeft();
                        break;
                    case RunEvent.EventOneofCase.RestoreProgress:
                        var progress = e.RestoreProgress;
                        Progress = RunPercent.Of(progress) ?? 0;
                        ProgressText = _strings.Format("Restore_Progress", progress.FilesDone, progress.FilesTotal, progress.CurrentPath);
                        ProgressDetail = _strings.Format(
                            "Restore_ProgressDetail",
                            SizeText.Of(_strings, progress.BytesDone),
                            SizeText.Of(_strings, progress.BytesTotal),
                            progress.FilesDone,
                            progress.FilesTotal);
                        CurrentFile = progress.CurrentPath;
                        _timeLeft?.Add(progress.BytesDone, progress.BytesTotal);
                        UpdateTimeLeft();
                        Advance(items, progress.CurrentPath);
                        break;
                    case RunEvent.EventOneofCase.Warning when e.Warning.Path.Length > 0 && SkipCodes.Contains(e.Warning.Code):
                        skipped.Add(e.Warning);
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
        finally
        {
            StopTimeLeft();
        }
    }

    /// <summary>
    /// Starts working out the time left of the run that just started, from no bytes done now, and again every
    /// <see cref="TimeLeftInterval"/> until it ends.
    /// </summary>
    private void StartTimeLeft()
    {
        StopTimeLeft();
        var timeLeft = _timeLeft = new TimeLeft(_time);
        timeLeft.Add(0, 0);
        var ui = SynchronizationContext.Current;
        _timeLeftTick = _time.CreateTimer(
            _ =>
            {
                if (ui is null)
                {
                    return;
                }

                ui.Post(
                    _ =>
                    {
                        if (_timeLeft == timeLeft)
                        {
                            UpdateTimeLeft();
                        }
                    },
                    null);
            },
            null,
            TimeLeftInterval,
            TimeLeftInterval);
    }

    private void UpdateTimeLeft() => TimeLeftText = ViewModels.TimeLeftText.Of(_strings, _timeLeft?.Estimate());

    /// <summary>Stops working out the time left: the run ended (or the screen closed).</summary>
    private void StopTimeLeft()
    {
        _timeLeftTick?.Dispose();
        _timeLeftTick = null;
        _timeLeft = null;
        TimeLeftText = string.Empty;
    }

    /// <summary>
    /// Marks the item holding <paramref name="current"/> as being written and the one written before it (the service
    /// restores in order) as done.
    /// </summary>
    private void Advance(List<RestoreItem> items, string current)
    {
        if (current.Length == 0 || items.FirstOrDefault(i => i.Holds(current)) is not { } now || now.IsRunning)
        {
            return;
        }

        foreach (var item in items.Where(i => i.IsRunning))
        {
            item.State = RestoreItemState.Done;
        }

        now.State = RestoreItemState.Running;
        UpdateItemsSummary();
    }

    private string Describe(RunInfo run, string target)
    {
        var summary = run.RestoreSummary ?? new RestoreSummary();
        var parts = new List<string>
        {
            summary.Files == 1
                ? _strings.Format("Restore_Done_File", SizeText.Of(_strings, summary.BytesWritten), target)
                : _strings.Format("Restore_Done_Files", summary.Files, SizeText.Of(_strings, summary.BytesWritten), target),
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
        CanRestoreSecurityDescriptors = _session.State == ServiceConnectionState.Connected && _session.IsAdministrator;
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
