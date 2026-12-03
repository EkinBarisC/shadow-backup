using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>A run in words, for Activity (and any screen that shows runs): kind, outcome, trigger, summary, explanation.</summary>
public static class RunText
{
    /// <summary>The triggers the service records (<c>RunInfo.trigger</c>); others are shown as the service wrote them.</summary>
    private static readonly Dictionary<string, string> TriggerKeys = new(StringComparer.Ordinal)
    {
        ["manual"] = "Run_Trigger_Manual",
        ["schedule"] = "Run_Trigger_Schedule",
        ["catch-up"] = "Run_Trigger_CatchUp",
        ["drive-connect"] = "Run_Trigger_DriveConnect",
        ["retention"] = "Run_Trigger_Retention",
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
            { Trigger: "retention" } => strings.Text("Run_Explanation_Retention"),
            { Kind: RunKind.Verify or RunKind.Prune, Trigger: "schedule" or "catch-up" } => strings.Text("Run_Explanation_Maintenance"),
            { Trigger: "catch-up" } => strings.Text("Run_Explanation_CatchUp"),
            { Trigger: "drive-connect" } => strings.Text("Run_Explanation_DriveConnect"),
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
        return run.StartedAt.ToDateTimeOffset().ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture);
    }

    /// <summary>What the run did, in one line; empty when it ended before it did anything.</summary>
    public static string Summary(IStrings strings, RunInfo run)
    {
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(run);
        return run switch
        {
            { Summary: { } backup } => strings.Format("Run_Summary_Backup", backup.Files, Size(strings, backup.BytesRead), Size(strings, backup.BytesAdded)),
            { RestoreSummary: { } restore } => strings.Format("Run_Summary_Restore", restore.Files, Size(strings, restore.BytesWritten)),
            { VerifySummary: { } verify } => strings.Format("Run_Summary_Verify", verify.Packs, verify.Problems),
            { PruneSummary: { } prune } => strings.Format("Run_Summary_Prune", Size(strings, prune.BytesFreed)),
            { ForgetSummary: { } forget } => strings.Format("Run_Summary_Forget", forget.Removed, forget.Kept),
            _ => string.Empty,
        };
    }

    /// <summary>A number of bytes in the largest unit that keeps it at least 1, in the user's culture.</summary>
    public static string Size(IStrings strings, long bytes)
    {
        ArgumentNullException.ThrowIfNull(strings);
        double value = bytes;
        var unit = 0;
        while (Math.Abs(value) >= 1024 && unit < 4)
        {
            value /= 1024;
            unit++;
        }

        return unit switch
        {
            0 => strings.Format("Size_Bytes", bytes),
            1 => strings.Format("Size_KB", value),
            2 => strings.Format("Size_MB", value),
            3 => strings.Format("Size_GB", value),
            _ => strings.Format("Size_TB", value),
        };
    }
}
