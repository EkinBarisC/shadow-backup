using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// One repository of the Repositories list, in words: destination, usage, whether the key is stored, maintenance
/// schedule, its owner for an administrator, which of its actions the user may take, its last on-demand verify, a
/// verify or prune in progress (from the event feed, whoever started it) and its recent verify and prune runs.
/// </summary>
public sealed partial class RepositoryItem : ObservableObject
{
    internal RepositoryItem(RepositoryInfo info, RepositoriesViewModel actions)
    {
        Info = info;
        Actions = actions;
    }

    /// <summary>The screen whose commands the repository's buttons run, with the repository as their parameter.</summary>
    public RepositoriesViewModel Actions { get; }

    public string Id => Info.Id;

    /// <summary>The repository as the service reported it last.</summary>
    [ObservableProperty]
    public partial RepositoryInfo Info { get; private set; }

    /// <summary>Its maintenance schedule as the service reported it; <see langword="null"/> before it was read.</summary>
    public MaintenanceInfo? Maintenance { get; private set; }

    [ObservableProperty]
    public partial string Name { get; private set; } = string.Empty;

    /// <summary>The destination folder.</summary>
    [ObservableProperty]
    public partial string Destination { get; private set; } = string.Empty;

    /// <summary>Local disk, external disk or network share.</summary>
    [ObservableProperty]
    public partial string Kind { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial DestinationKind DestinationKind { get; private set; }

    /// <summary>The card's meta line: the destination and its kind.</summary>
    [ObservableProperty]
    public partial string Meta { get; private set; } = string.Empty;

    /// <summary>What its backups take and the destination's free space.</summary>
    [ObservableProperty]
    public partial string UsageText { get; private set; } = string.Empty;

    /// <summary>The size of the user's files in it, each content once.</summary>
    [ObservableProperty]
    public partial string LogicalText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsNearlyFull { get; private set; }

    /// <summary>How much of the destination is used, from 0 to 1 (its usage bar); 0 when unknown.</summary>
    [ObservableProperty]
    public partial double UsedShare { get; private set; }

    /// <summary>How much of the destination the repository takes, from 0 to 1 (the usage bar's first segment); 0 when unknown.</summary>
    [ObservableProperty]
    public partial double StoredShare { get; private set; }

    /// <summary>The status pill: "Verifying" or "Pruning" while one runs, else whether the key is stored ("Ready", "Key forgotten").</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>Whether the status is a problem the user must act on (the key is forgotten).</summary>
    [ObservableProperty]
    public partial bool HasProblem { get; private set; }

    /// <summary>The verify or prune of this repository in progress; <see langword="null"/> when none runs.</summary>
    public RunInfo? MaintenanceRun { get; private set; }

    /// <summary>Whether a verify or prune of this repository is in progress (its progress block shows).</summary>
    [ObservableProperty]
    public partial bool IsMaintenanceRunning { get; private set; }

    /// <summary>What the run in progress does ("Verifying the repository"); empty when none runs.</summary>
    [ObservableProperty]
    public partial string ActivityText { get; private set; } = string.Empty;

    /// <summary>Whether the run in progress has not reported how far it is (a prune, or a verify before its first progress): its bar animates.</summary>
    [ObservableProperty]
    public partial bool IsMaintenanceProgressIndeterminate { get; private set; }

    /// <summary>Whether the verify in progress reported how far it is (its bar shows a value, not an animation).</summary>
    [ObservableProperty]
    public partial bool IsVerifyProgressKnown { get; private set; }

    /// <summary>How far the verify in progress is, from 0 to 100: the bytes it read out of their total.</summary>
    [ObservableProperty]
    public partial double VerifyProgressValue { get; private set; }

    /// <summary>"Reading all data · 42%" (a data verify), "Reading data · 42%" (one of a sample) or "Checking packs · 42%"; empty before any progress.</summary>
    [ObservableProperty]
    public partial string VerifyProgressText { get; private set; } = string.Empty;

    /// <summary>"1.2 MB of 3.4 MB": the bytes the verify read out of the total; empty before any progress.</summary>
    [ObservableProperty]
    public partial string VerifyBytesText { get; private set; } = string.Empty;

    /// <summary>"No damage so far" or how many problems the verify found so far; empty before any progress.</summary>
    [ObservableProperty]
    public partial string VerifyProblemsText { get; private set; } = string.Empty;

    /// <summary>About how long the verify has left ("about 3 minutes left"); empty while there is no estimate.</summary>
    [ObservableProperty]
    public partial string VerifyTimeLeftText { get; private set; } = string.Empty;

    /// <summary>What stopping the run in progress does; empty when none runs or there is nothing to reassure about.</summary>
    [ObservableProperty]
    public partial string StopNote { get; private set; } = string.Empty;

    /// <summary>Stop: the run's owner or an administrator, as the service authorizes Runs.Cancel.</summary>
    [ObservableProperty]
    public partial bool CanStop { get; private set; }

    /// <summary>Its recent verify and prune runs, newest first.</summary>
    public ObservableCollection<RunRow> RecentMaintenance { get; } = [];

    /// <summary>Whether it has recent verify or prune runs to list.</summary>
    [ObservableProperty]
    public partial bool HasRecentMaintenance { get; private set; }

    /// <summary>Whether the service holds its key, and what it means when not.</summary>
    [ObservableProperty]
    public partial string KeyText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string MaintenanceText { get; private set; } = string.Empty;

    /// <summary>"Owner: DOMAIN\user", for an administrator; empty otherwise.</summary>
    [ObservableProperty]
    public partial string Owner { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowsOwner { get; private set; }

    /// <summary>Forget key: its owner or an administrator, while the key is stored.</summary>
    [ObservableProperty]
    public partial bool CanForgetKey { get; private set; }

    /// <summary>Unlock: while the key is not stored (anyone who knows the password).</summary>
    [ObservableProperty]
    public partial bool CanUnlock { get; private set; }

    /// <summary>New recovery key: its owner or an administrator, with the key stored.</summary>
    [ObservableProperty]
    public partial bool CanNewRecoveryKey { get; private set; }

    /// <summary>Verify: any member, with the key stored.</summary>
    [ObservableProperty]
    public partial bool CanVerify { get; private set; }

    /// <summary>Change password, remove, edit maintenance: administrators only (as the list's own flags).</summary>
    [ObservableProperty]
    public partial bool CanAdminister { get; private set; }

    [ObservableProperty]
    public partial bool IsVerifying { get; internal set; }

    /// <summary>What the last on-demand verify found; empty before one.</summary>
    [ObservableProperty]
    public partial string VerifyResult { get; internal set; } = string.Empty;

    /// <summary>The problems the last verify found, one line each.</summary>
    public ObservableCollection<string> VerifyProblems { get; } = [];

    internal void Update(RepositoryInfo info, RepositoryUsage? usage, bool isAdministrator, IStrings strings)
    {
        Info = info;
        Name = info.Name;
        Destination = info.Path;
        Kind = strings.Text(info.DestinationKind switch
        {
            DestinationKind.External => "Repositories_Kind_External",
            DestinationKind.Smb => "Repositories_Kind_Smb",
            _ => "Repositories_Kind_Local",
        });
        DestinationKind = info.DestinationKind;
        Meta = strings.Format("Repositories_Meta", info.Path, Kind);
        UsageText = ViewModels.UsageText.Summary(strings, usage);
        LogicalText = ViewModels.UsageText.Logical(strings, usage);
        IsNearlyFull = ViewModels.UsageText.IsNearlyFull(usage);
        UsedShare = usage is { TotalBytes: > 0 } ? Math.Clamp(1 - ((double)usage.FreeBytes / usage.TotalBytes), 0, 1) : 0;
        StoredShare = usage is { TotalBytes: > 0 } ? Math.Clamp((double)usage.StoredBytes / usage.TotalBytes, 0, 1) : 0;
        KeyText = strings.Text(info.KeyStored ? "Repositories_Key_Stored" : "Repositories_Key_Forgotten");
        Owner = isAdministrator ? OwnerText.Label(strings, info.OwnerSid) : string.Empty;
        ShowsOwner = isAdministrator;

        // As the service authorizes them (ADR 0008): ForgetKey and NewRecoveryKey need the owner or an administrator.
        var ownerOrAdministrator = isAdministrator || CurrentUser.Owns(info.OwnerSid);
        CanForgetKey = ownerOrAdministrator && info.KeyStored;
        CanNewRecoveryKey = ownerOrAdministrator && info.KeyStored;
        CanUnlock = !info.KeyStored;
        CanVerify = info.KeyStored;
        CanAdminister = isAdministrator;
        UpdateStatus(isAdministrator, strings);
    }

    /// <summary>
    /// Shows <paramref name="live"/>, a verify or prune of this repository in progress with its latest progress
    /// (<see langword="null"/> for none), and for a verify about how long it has left (<paramref name="timeLeft"/>).
    /// A prune shows the step it is on once it reports one; it has no percent, so its bar stays indeterminate.
    /// </summary>
    internal void UpdateMaintenanceRun(LiveRun? live, TimeSpan? timeLeft, bool isAdministrator, IStrings strings)
    {
        var run = live?.Run;
        UpdateVerifyProgress(live?.Progress is { ProgressCase: RunProgressEvent.ProgressOneofCase.Verify } progress ? progress.Verify : null, timeLeft, strings);
        MaintenanceRun = run;
        IsMaintenanceRunning = run is not null;
        IsMaintenanceProgressIndeterminate = run is not null && !IsVerifyProgressKnown;
        ActivityText = run is null ? string.Empty : strings.Text(ActivityKey(run, live?.Progress));
        StopNote = run is { Kind: RunKind.Verify } ? strings.Text("Repositories_StopNote_Verify") : string.Empty;
        UpdateStatus(isAdministrator, strings);
    }

    private static string ActivityKey(RunInfo run, RunProgressEvent? progress) =>
        run.Kind != RunKind.Prune ? "Repositories_Activity_Verify"
        : progress is { ProgressCase: RunProgressEvent.ProgressOneofCase.Prune } ? progress.Prune.Step switch
        {
            PruneStep.Mark => "Repositories_Activity_Prune_Mark",
            PruneStep.Plan => "Repositories_Activity_Prune_Plan",
            PruneStep.Repack => "Repositories_Activity_Prune_Repack",
            PruneStep.Reindex => "Repositories_Activity_Prune_Reindex",
            PruneStep.Delete => "Repositories_Activity_Prune_Delete",
            _ => "Repositories_Activity_Prune",
        }
        : "Repositories_Activity_Prune";

    private void UpdateVerifyProgress(VerifyProgress? progress, TimeSpan? timeLeft, IStrings strings)
    {
        IsVerifyProgressKnown = progress is { PacksTotal: > 0 };
        if (progress is null)
        {
            VerifyProgressValue = 0;
            VerifyProgressText = VerifyBytesText = VerifyProblemsText = VerifyTimeLeftText = string.Empty;
            return;
        }

        var share = progress.BytesTotal > 0 ? (double)progress.BytesDone / progress.BytesTotal
            : progress.PacksTotal > 0 ? (double)progress.PacksDone / progress.PacksTotal
            : 0;
        VerifyProgressValue = Math.Clamp(share * 100, 0, 100);
        var percent = (int)Math.Floor(VerifyProgressValue);
        VerifyProgressText = strings.Format(progress.ReadsSample ? "Repositories_Verify_ReadingSample" : progress.ReadData ? "Repositories_Verify_ReadingAll" : "Repositories_Verify_Checking", percent);
        VerifyBytesText = progress.BytesTotal > 0
            ? strings.Format("Repositories_Verify_Bytes", SizeText.Of(strings, progress.BytesDone), SizeText.Of(strings, progress.BytesTotal))
            : string.Empty;
        VerifyProblemsText = progress.Problems switch
        {
            0 => strings.Text("Repositories_Verify_NoDamage"),
            1 => strings.Text("Repositories_Verify_Problem"),
            var count => strings.Format("Repositories_Verify_Problems", count),
        };

        // Once every pack is checked only the snapshots' trees are left, which read little: no estimate then.
        VerifyTimeLeftText = progress.PacksDone < progress.PacksTotal ? TimeLeftText.Of(strings, timeLeft) : string.Empty;
    }

    internal void UpdateRecentMaintenance(IEnumerable<RunInfo> runs, IStrings strings, DateTimeOffset now)
    {
        RecentMaintenance.ReplaceWith(runs.Select(run => new RunRow(run, strings, now)));
        HasRecentMaintenance = RecentMaintenance.Count > 0;
    }

    private void UpdateStatus(bool isAdministrator, IStrings strings)
    {
        CanStop = MaintenanceRun is { } run && (isAdministrator || CurrentUser.Owns(run.OwnerSid));
        HasProblem = MaintenanceRun is null && !Info.KeyStored;
        StatusText = strings.Text(MaintenanceRun switch
        {
            { Kind: RunKind.Prune } => "Repositories_Status_Pruning",
            not null => "Repositories_Status_Verifying",
            null when !Info.KeyStored => "Repositories_Status_KeyForgotten",
            _ => "Repositories_Status_Ready",
        });
    }

    internal void UpdateMaintenance(MaintenanceInfo? maintenance, IStrings strings)
    {
        Maintenance = maintenance;
        MaintenanceText = maintenance is null ? string.Empty : MaintenanceSummary(strings, maintenance.Schedule);
    }

    /// <summary>"Prune every 7 days, verify every 7 days, read 5% of the data every 30 days", or that there is none.</summary>
    internal static string MaintenanceSummary(IStrings strings, MaintenanceSchedule schedule)
    {
        var parts = new List<string>();
        if (schedule.PruneEveryDays > 0)
        {
            parts.Add(strings.Format("Maintenance_Prune", schedule.PruneEveryDays));
        }

        if (schedule.VerifyEveryDays > 0)
        {
            parts.Add(strings.Format("Maintenance_Verify", schedule.VerifyEveryDays));
        }

        if (schedule.DataVerifyEveryDays > 0)
        {
            parts.Add(strings.Format("Maintenance_DataVerify", schedule.DataVerifyPercent, schedule.DataVerifyEveryDays));
        }

        if (parts.Count == 0)
        {
            return strings.Text("Maintenance_None");
        }

        if (schedule.NotOnBattery)
        {
            parts.Add(strings.Text("Maintenance_NotOnBattery"));
        }

        return string.Join(strings.Text("Maintenance_Separator"), parts);
    }
}

/// <summary>The maintenance schedule form (administrators): the intervals in days (0 for never), the data share and the battery condition.</summary>
public sealed partial class MaintenanceEditorViewModel : ObservableObject
{
    internal MaintenanceEditorViewModel(RepositoryItem repository, MaintenanceSchedule schedule)
    {
        Repository = repository;
        PruneEveryDays = schedule.PruneEveryDays;
        VerifyEveryDays = schedule.VerifyEveryDays;
        DataVerifyEveryDays = schedule.DataVerifyEveryDays;
        DataVerifyPercent = schedule.DataVerifyPercent;
        NotOnBattery = schedule.NotOnBattery;
    }

    public RepositoryItem Repository { get; }

    [ObservableProperty]
    public partial double PruneEveryDays { get; set; }

    [ObservableProperty]
    public partial double VerifyEveryDays { get; set; }

    [ObservableProperty]
    public partial double DataVerifyEveryDays { get; set; }

    /// <summary>The share of packs a data verify reads, in percent (1 to 100).</summary>
    [ObservableProperty]
    public partial double DataVerifyPercent { get; set; }

    [ObservableProperty]
    public partial bool NotOnBattery { get; set; }

    /// <summary>Why the service refused the schedule; empty otherwise.</summary>
    [ObservableProperty]
    public partial string ErrorMessage { get; internal set; } = string.Empty;

    internal MaintenanceSchedule Schedule() => new()
    {
        PruneEveryDays = Days(PruneEveryDays),
        VerifyEveryDays = Days(VerifyEveryDays),
        DataVerifyEveryDays = Days(DataVerifyEveryDays),
        DataVerifyPercent = Days(DataVerifyPercent),
        NotOnBattery = NotOnBattery,
    };

    // A cleared NumberBox gives NaN: never.
    private static uint Days(double value) => double.IsNaN(value) || value <= 0 ? 0 : (uint)Math.Round(Math.Min(value, uint.MaxValue));
}
