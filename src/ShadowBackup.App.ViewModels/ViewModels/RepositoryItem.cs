using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// One repository of the Repositories list, in words: destination, usage, whether the key is stored, maintenance
/// schedule, its owner for an administrator, which of its actions the user may take, and its last on-demand verify.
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

    /// <summary>What its backups take and the destination's free space.</summary>
    [ObservableProperty]
    public partial string UsageText { get; private set; } = string.Empty;

    /// <summary>The size of the user's files in it, each content once.</summary>
    [ObservableProperty]
    public partial string LogicalText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsNearlyFull { get; private set; }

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
        UsageText = ViewModels.UsageText.Summary(strings, usage);
        LogicalText = ViewModels.UsageText.Logical(strings, usage);
        IsNearlyFull = ViewModels.UsageText.IsNearlyFull(usage);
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
