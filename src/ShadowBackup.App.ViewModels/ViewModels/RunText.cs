using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>A run in words, for Activity (and any screen that shows runs): kind, outcome, trigger, summary, explanation.</summary>
public static class RunText
{
    /// <summary>The triggers the service records (<c>RunInfo.trigger</c>); others are shown as the service wrote them.</summary>
    private static readonly Dictionary<string, string> TriggerKeys = new(StringComparer.Ordinal)
    {
        [RunTrigger.Manual] = "Run_Trigger_Manual",
        [RunTrigger.Schedule] = "Run_Trigger_Schedule",
        [RunTrigger.CatchUp] = "Run_Trigger_CatchUp",
        [RunTrigger.DriveConnect] = "Run_Trigger_DriveConnect",
        [RunTrigger.Retention] = "Run_Trigger_Retention",
    };

    public static string Kind(IStrings strings, RunKind kind)
    {
        ArgumentNullException.ThrowIfNull(strings);
        return strings.Text($"Run_Kind_{kind}");
    }

    public static string Outcome(IStrings strings, RunStatus status)
    {
        ArgumentNullException.ThrowIfNull(strings);
        return strings.Text($"Run_Status_{status}");
    }

    public static string Trigger(IStrings strings, string trigger)
    {
        ArgumentNullException.ThrowIfNull(strings);
        return TriggerKeys.TryGetValue(trigger, out var key) ? strings.Text(key) : trigger;
    }

    public static string Plan(IStrings strings, RunInfo run)
    {
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(run);
        return run.PlanName.Length > 0 ? run.PlanName : strings.Text("Run_NoPlan");
    }

    /// <summary>
    /// Why a run looks the way it does, in plain language, for the runs the glossary would otherwise be needed for:
    /// Skipped (with the service's reason), Interrupted, the retention forget, and maintenance runs. Empty for others.
    /// </summary>
    public static string Explanation(IStrings strings, RunInfo run)
    {
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(run);
        return run switch
        {
            { Status: RunStatus.Skipped } => strings.Format("Run_Explanation_Skipped", ServiceText.ErrorOf(strings, run)),
            { Status: RunStatus.Interrupted } => strings.Text("Run_Explanation_Interrupted"),
            { Trigger: RunTrigger.Retention } => strings.Text("Run_Explanation_Retention"),
            { Kind: RunKind.Verify or RunKind.Prune, Trigger: RunTrigger.Schedule or RunTrigger.CatchUp } => strings.Text("Run_Explanation_Maintenance"),
            { Trigger: RunTrigger.CatchUp } => strings.Text("Run_Explanation_CatchUp"),
            { Trigger: RunTrigger.DriveConnect } => strings.Text("Run_Explanation_DriveConnect"),
            { TriggerDetails.Length: > 0 } => ServiceText.TriggerDetailsOf(strings, run),
            _ => string.Empty,
        };
    }

    /// <summary>From start to end, or until <paramref name="now"/> for a run in progress.</summary>
    public static string Duration(IStrings strings, RunInfo run, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(run);
        var duration = (run.EndedAt?.ToDateTimeOffset() ?? now) - run.StartedAt.ToDateTimeOffset();
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        return duration.TotalMinutes < 1 ? strings.Format("Duration_Seconds", (int)duration.TotalSeconds)
            : duration.TotalHours < 1 ? strings.Format("Duration_Minutes", (int)duration.TotalMinutes, duration.Seconds)
            : strings.Format("Duration_Hours", (int)duration.TotalHours, duration.Minutes);
    }

    /// <summary>The start time, in the user's time zone and culture.</summary>
    public static string StartedAt(RunInfo run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return TimeText.Local(run.StartedAt, TimeZoneInfo.Local);
    }

    /// <summary>What the run did, in one line; empty when it ended before it did anything.</summary>
    public static string Summary(IStrings strings, RunInfo run)
    {
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(run);
        return run switch
        {
            { Summary: { } backup } => strings.Format("Run_Summary_Backup", backup.Files, SizeText.Of(strings, backup.BytesRead), SizeText.Of(strings, backup.BytesAdded)),
            { RestoreSummary: { } restore } => strings.Format("Run_Summary_Restore", restore.Files, SizeText.Of(strings, restore.BytesWritten)),
            { VerifySummary: { } verify } => strings.Format("Run_Summary_Verify", verify.Packs, verify.Problems),
            { PruneSummary: { } prune } => strings.Format("Run_Summary_Prune", SizeText.Of(strings, prune.BytesFreed)),
            { ForgetSummary: { } forget } => strings.Format("Run_Summary_Forget", forget.Removed, forget.Kept),
            _ => string.Empty,
        };
    }
}
