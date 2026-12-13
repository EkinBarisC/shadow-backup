using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>A plan's row on Home: done (it has a backup), running, or waiting (for its first backup or its conditions).</summary>
public enum HomePlanState
{
    Done,
    Running,
    Waiting,
}

/// <summary>A plan on Home: its last successful backup, its next run, what it waits for, and "Back up now".</summary>
public sealed partial class HomePlanItem : ObservableObject
{
    internal HomePlanItem(string id, HomeViewModel home)
    {
        Id = id;
        BackUpNowCommand = new AsyncRelayCommand(() => home.BackUpNowAsync(Id));
    }

    public string Id { get; }

    [ObservableProperty]
    public partial string Name { get; private set; } = string.Empty;

    /// <summary>Whose plan it is, in words; shown to administrators, who see every account's plans.</summary>
    [ObservableProperty]
    public partial string Owner { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowsOwner { get; private set; }

    /// <summary>When its last successful backup was, or that it never had one.</summary>
    [ObservableProperty]
    public partial string LastSuccess { get; private set; } = string.Empty;

    /// <summary>When its next scheduled backup is, or that it has none (manual only, or paused).</summary>
    [ObservableProperty]
    public partial string NextRun { get; private set; } = string.Empty;

    /// <summary>What a scheduled backup waits for (AC power, the disk); empty when none waits.</summary>
    [ObservableProperty]
    public partial string Waiting { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsWaiting { get; private set; }

    /// <summary>Whether a backup of the plan is in progress.</summary>
    [ObservableProperty]
    public partial bool IsRunning { get; private set; }

    /// <summary>Its row's state.</summary>
    [ObservableProperty]
    public partial HomePlanState State { get; private set; } = HomePlanState.Waiting;

    /// <summary><see cref="State"/> in words (the row never says it by colour alone).</summary>
    [ObservableProperty]
    public partial string StateText { get; private set; } = string.Empty;

    /// <summary>Its last successful backup is older than its schedule's interval plus a grace.</summary>
    [ObservableProperty]
    public partial bool IsOverdue { get; private set; }

    /// <summary>How its last backup ended; <see langword="null"/> before its first.</summary>
    [ObservableProperty]
    public partial RunStatus? LastRunStatus { get; private set; }

    /// <summary>The accessible name of its "Back up now" button, which says which plan.</summary>
    [ObservableProperty]
    public partial string BackUpNowName { get; private set; } = string.Empty;

    /// <summary>Starts a backup of the plan now.</summary>
    public IAsyncRelayCommand BackUpNowCommand { get; }

    internal void Update(PlanInfo plan, bool running, bool overdue, string? owner, IStrings strings, TimeZoneInfo zone)
    {
        IsOverdue = overdue;
        Name = plan.Definition.Name;
        BackUpNowName = strings.Format("Home_BackUpNow_Name", Name);
        Owner = owner ?? string.Empty;
        ShowsOwner = owner is not null;
        LastSuccess = plan.LastSucceededAt is { } succeeded
            ? strings.Format("Home_LastSuccess", TimeText.Local(succeeded, zone))
            : strings.Text("Home_LastSuccess_Never");
        NextRun = plan switch
        {
            { Paused: true } => strings.Text("Home_NextRun_Paused"),
            { NextRunAt: { } next } => strings.Format("Home_NextRun", TimeText.Local(next, zone)),
            _ => strings.Text("Home_NextRun_None"),
        };
        IsWaiting = plan.WaitingForConditions;
        Waiting = !plan.WaitingForConditions ? string.Empty : plan.WaitingReason switch
        {
            PlanWaitingReason.Battery => strings.Text("Home_Waiting_Battery"),
            PlanWaitingReason.Idle => strings.Text("Home_Waiting_Idle"),
            PlanWaitingReason.DriveNotConnected => strings.Text("Home_Waiting_DriveNotConnected"),
            _ => strings.Text("Home_Waiting_Conditions"),
        };
        IsRunning = running;
        LastRunStatus = plan.LastRun?.Status;
        State = running ? HomePlanState.Running
            : plan.LastSucceededAt is null || plan.WaitingForConditions ? HomePlanState.Waiting
            : HomePlanState.Done;
        StateText = strings.Text(State switch
        {
            HomePlanState.Done => "Home_PlanState_Done",
            HomePlanState.Running => "Home_PlanState_Running",
            _ => "Home_PlanState_Waiting",
        });
    }
}

/// <summary>
/// A run in progress on Home: what it does, when it started, its live progress as separate values for the metric row
/// (scanned, changed, written, speed; percent where the progress has a total), the current path, and stop.
/// </summary>
public sealed partial class HomeRunItem : ObservableObject
{
    internal HomeRunItem(string id, HomeViewModel home)
    {
        Id = id;
        CancelCommand = new AsyncRelayCommand(() => home.CancelAsync(Id));
    }

    public string Id { get; }

    /// <summary>What the run does ("Backing up Documents").</summary>
    [ObservableProperty]
    public partial string Title { get; private set; } = string.Empty;

    /// <summary>When it started ("Started at 6/1/2026 1:51 PM").</summary>
    [ObservableProperty]
    public partial string StartedText { get; private set; } = string.Empty;

    /// <summary>Whose run it is, in words; shown to administrators.</summary>
    [ObservableProperty]
    public partial string Owner { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowsOwner { get; private set; }

    /// <summary>Files done so far.</summary>
    [ObservableProperty]
    public partial long Files { get; private set; }

    [ObservableProperty]
    public partial string FilesText { get; private set; } = string.Empty;

    /// <summary>Bytes read (a backup) or written (a restore) so far, in words.</summary>
    [ObservableProperty]
    public partial string BytesText { get; private set; } = string.Empty;

    /// <summary>
    /// How far it is, from 0 to 1; <see langword="null"/> when its progress has no total (a backup's has one once its
    /// sources are counted: bytes read or reused of the bytes they hold, 100% when they hold none).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPercent), nameof(PercentValue))]
    public partial double? Percent { get; private set; }

    /// <summary>Whether <see cref="Percent"/> is known; the view hides the percent and shows a busy bar otherwise.</summary>
    public bool HasPercent => Percent is not null;

    /// <summary><see cref="Percent"/> from 0 to 100, for the progress bar; 0 when unknown.</summary>
    public double PercentValue => (Percent ?? 0) * 100;

    /// <summary><see cref="Percent"/> in words ("62%"); "Scanning…" while a backup counts its sources; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPercentText))]
    public partial string PercentText { get; private set; } = string.Empty;

    /// <summary>Whether <see cref="PercentText"/> says anything (a percent, or "Scanning…").</summary>
    public bool HasPercentText => PercentText.Length > 0;

    /// <summary>
    /// A backup still counting its sources: no percent yet, never one from an earlier snapshot. A backup whose count gave
    /// up is not scanning: it shows no percent for the rest of the run.
    /// </summary>
    [ObservableProperty]
    public partial bool IsScanning { get; private set; }

    /// <summary>About how long it has left, in words ("about 12 minutes left"); empty without an estimate.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTimeLeft))]
    public partial string TimeLeftText { get; private set; } = string.Empty;

    public bool HasTimeLeft => TimeLeftText.Length > 0;

    /// <summary>Files gone through so far: read, or reused unchanged from the last snapshot.</summary>
    [ObservableProperty]
    public partial long ScannedFiles { get; private set; }

    /// <summary>Bytes of file content gone through so far: read, or reused unchanged.</summary>
    [ObservableProperty]
    public partial long ScannedBytes { get; private set; }

    /// <summary>What it went through, in words ("1,240 files · 46.5 GB").</summary>
    [ObservableProperty]
    public partial string ScannedText { get; private set; } = string.Empty;

    /// <summary>Bytes of changed or new content a backup read; <see langword="null"/> for a run that has none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanged))]
    public partial long? ChangedBytes { get; private set; }

    public bool HasChanged => ChangedBytes is not null;

    [ObservableProperty]
    public partial string ChangedText { get; private set; } = string.Empty;

    /// <summary>
    /// Bytes written so far: what a backup added to the repository, or what a restore wrote; <see langword="null"/>
    /// until the run reports progress.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWritten))]
    public partial long? WrittenBytes { get; private set; }

    public bool HasWritten => WrittenBytes is not null;

    [ObservableProperty]
    public partial string WrittenText { get; private set; } = string.Empty;

    /// <summary>The average speed since it started, in bytes per second; <see langword="null"/> until it is known.</summary>
    [ObservableProperty]
    public partial double? BytesPerSecond { get; private set; }

    /// <summary><see cref="BytesPerSecond"/> in words ("85 MB/s"); empty until it is known.</summary>
    [ObservableProperty]
    public partial string SpeedText { get; private set; } = string.Empty;

    /// <summary>The file or folder it works on now.</summary>
    [ObservableProperty]
    public partial string CurrentPath { get; private set; } = string.Empty;

    /// <summary>The accessible name of its stop button, which says which run.</summary>
    [ObservableProperty]
    public partial string CancelName { get; private set; } = string.Empty;

    /// <summary>Asks the service to cancel the run.</summary>
    public IAsyncRelayCommand CancelCommand { get; }

    internal void Update(LiveRun live, string? owner, IStrings strings, DateTimeOffset now, TimeZoneInfo zone, TimeSpan? timeLeft)
    {
        var run = live.Run;
        Owner = owner ?? string.Empty;
        ShowsOwner = owner is not null;
        Title = TitleOf(run, strings);
        CancelName = strings.Format("Home_CancelRun_Name", Title);
        StartedText = run.StartedAt is null ? string.Empty : strings.Format("Home_Run_Started", TimeText.Local(run.StartedAt, zone));
        var (files, bytes, path) = live.Progress switch
        {
            { ProgressCase: RunProgressEvent.ProgressOneofCase.Backup, Backup: var backup } => (backup.Files, backup.BytesRead, backup.CurrentPath),
            { ProgressCase: RunProgressEvent.ProgressOneofCase.Restore, Restore: var restore } => (restore.FilesDone, restore.BytesDone, restore.CurrentPath),
            _ => (0L, 0L, string.Empty),
        };
        Files = files;
        FilesText = files == 1 ? strings.Text("Home_Run_OneFile") : strings.Format("Home_Run_Files", files);
        BytesText = strings.Format("Home_Run_Bytes", SizeText.Of(strings, bytes));
        CurrentPath = path;

        (ScannedBytes, ChangedBytes, WrittenBytes, Percent) = live.Progress switch
        {
            { ProgressCase: RunProgressEvent.ProgressOneofCase.Backup, Backup: var backup } =>
                (backup.BytesRead + backup.BytesReused, backup.BytesRead, backup.BytesAdded, BackupPercent(backup)),
            { ProgressCase: RunProgressEvent.ProgressOneofCase.Restore, Restore: var restore } =>
                (restore.BytesDone, (long?)null, restore.BytesDone, restore.BytesTotal > 0 ? Math.Clamp((double)restore.BytesDone / restore.BytesTotal, 0, 1) : null),
            _ => (0L, (long?)null, (long?)null, (double?)null),
        };
        ScannedFiles = files;
        ScannedText = strings.Format("Home_Run_Scanned", FilesText, SizeText.Of(strings, ScannedBytes));
        ChangedText = ChangedBytes is { } changed ? SizeText.Of(strings, changed) : string.Empty;
        WrittenText = WrittenBytes is { } written ? SizeText.Of(strings, written) : string.Empty;
        IsScanning = live.Progress is { ProgressCase: RunProgressEvent.ProgressOneofCase.Backup, Backup: { CountingFinished: false, CountingFailed: false } };
        PercentText = Percent is { } percent ? strings.Format("Home_Run_Percent", Math.Floor(percent * 100))
            : IsScanning ? strings.Text("Home_Run_Scanning")
            : string.Empty;
        TimeLeftText = ViewModels.TimeLeftText.Of(strings, timeLeft);

        // The average since it started: steadier than the speed between two reports, which jumps with every file.
        var elapsed = run.StartedAt is null ? TimeSpan.Zero : now - run.StartedAt.ToDateTimeOffset();
        BytesPerSecond = elapsed >= TimeSpan.FromSeconds(1) && bytes > 0 ? Math.Round(bytes / elapsed.TotalSeconds, 1) : null;
        SpeedText = BytesPerSecond is { } speed ? strings.Format("Home_Run_Speed", SizeText.Of(strings, (long)speed)) : string.Empty;
    }

    /// <summary>How far a backup is once its sources are counted (bytes read or reused of those they hold); <see langword="null"/> before.</summary>
    internal static double? BackupPercent(BackupProgress backup) => !backup.CountingFinished ? null
        : backup.TotalBytes <= 0 ? 1
        : Math.Clamp((double)(backup.BytesRead + backup.BytesReused) / backup.TotalBytes, 0, 1);

    /// <summary>The run in a few words ("Backing up Docs", "Verifying laptop").</summary>
    internal static string TitleOf(RunInfo run, IStrings strings) => run.Kind switch
    {
        RunKind.Backup when run.PlanName.Length > 0 => strings.Format("Home_Run_PlanBackup", run.PlanName),
        RunKind.Backup => strings.Format("Home_Run_Backup", run.RepositoryName),
        RunKind.Restore => strings.Format("Home_Run_Restore", run.RepositoryName),
        RunKind.Verify => strings.Format("Home_Run_Verify", run.RepositoryName),
        RunKind.Forget => strings.Format("Home_Run_Forget", run.RepositoryName),
        RunKind.Prune => strings.Format("Home_Run_Prune", run.RepositoryName),
        _ => strings.Format("Home_Run_Keys", run.RepositoryName),
    };
}

/// <summary>A repository on Home: its usage, and whether its destination is nearly full.</summary>
public sealed partial class HomeRepositoryItem : ObservableObject
{
    internal HomeRepositoryItem(string id) => Id = id;

    public string Id { get; }

    [ObservableProperty]
    public partial string Name { get; private set; } = string.Empty;

    /// <summary>What its backups take and the destination's free space, in words.</summary>
    [ObservableProperty]
    public partial string UsageText { get; private set; } = string.Empty;

    /// <summary>How much of the destination is used, from 0 to 1; 0 when unknown.</summary>
    [ObservableProperty]
    public partial double UsedShare { get; private set; }

    [ObservableProperty]
    public partial bool IsNearlyFull { get; private set; }

    internal void Update(RepositoryInfo repository, RepositoryUsage? usage, IStrings strings)
    {
        Name = repository.Name;
        UsageText = ViewModels.UsageText.Summary(strings, usage);
        UsedShare = usage is { TotalBytes: > 0 } ? 1 - (double)usage.FreeBytes / usage.TotalBytes : 0;
        IsNearlyFull = ViewModels.UsageText.IsNearlyFull(usage);
    }
}
