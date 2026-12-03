using System.Security.Principal;

using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>One plan of the Plans list, in words: status, last result, next run, and its owner for an administrator.</summary>
public sealed record PlanItem
{
    public PlanItem(PlanInfo plan, RunInfo? lastBackup, bool showOwner, IStrings strings)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(strings);
        Info = plan;
        LastBackup = lastBackup;
        Id = plan.Id;
        Name = plan.Definition.Name;
        Repository = plan.RepositoryName.Length > 0 ? plan.RepositoryName : strings.Text("Plans_RepositoryGone");
        Status = strings.Text(plan.Paused ? "Plans_Status_Paused" : plan.WaitingForConditions ? "Plans_Status_Waiting" : "Plans_Status_Active");
        LastResult = lastBackup is null
            ? strings.Text("Plans_LastResult_Never")
            : strings.Format("Plans_LastResult", RunText.Outcome(strings, lastBackup.Status), RunText.StartedAt(lastBackup));
        NextRun = plan.NextRunAt is { } next
            ? next.ToDateTimeOffset().ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)
            : strings.Text(plan.Paused ? "Plans_NextRun_Paused"
                : plan.Definition.Triggers.Any(t => t.KindCase == PlanTrigger.KindOneofCase.DriveConnect) ? "Plans_NextRun_DriveConnect"
                : "Plans_NextRun_None");
        Owner = showOwner ? strings.Format("Plans_Owner", OwnerText.Name(plan.OwnerSid)) : string.Empty;
    }

    /// <summary>The plan as the service reported it.</summary>
    public PlanInfo Info { get; }

    /// <summary>The plan's latest backup run; <see langword="null"/> when it never ran.</summary>
    public RunInfo? LastBackup { get; }

    public string Id { get; }

    public string Name { get; }

    public string Repository { get; }

    /// <summary>Active, paused, or waiting for its conditions.</summary>
    public string Status { get; }

    /// <summary>How the latest backup went, and when.</summary>
    public string LastResult { get; }

    /// <summary>When its triggers next start a run, or why they will not.</summary>
    public string NextRun { get; }

    /// <summary>"Owner: DOMAIN\user", for an administrator; empty for a standard user (every plan is theirs).</summary>
    public string Owner { get; }

    public bool IsPaused => Info.Paused;
}

/// <summary>An account in words.</summary>
public static class OwnerText
{
    /// <summary>The account name of <paramref name="sid"/> (DOMAIN\user), or the SID itself when Windows cannot name it.</summary>
    public static string Name(string sid)
    {
        try
        {
            return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
        }
        // Not mapped, not a SID, or no domain controller to ask.
        catch (Exception ex) when (ex is SystemException)
        {
            return sid;
        }
    }
}
