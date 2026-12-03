using System.Globalization;

using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>A registered repository the Restore screen can show the snapshots of.</summary>
public sealed record RepositoryChoice(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>A plan to narrow the timeline to; <see cref="Id"/> is <see langword="null"/> for "every snapshot".</summary>
public sealed record PlanChoice(string? Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>One day of the timeline (in the user's time zone) and its snapshots, newest first.</summary>
public sealed record TimelineDay(DateOnly Date, string Title, IReadOnlyList<TimelineSnapshot> Snapshots);

/// <summary>One snapshot on the timeline.</summary>
/// <param name="Id">The full snapshot ID.</param>
/// <param name="Time">When it was taken, in the user's time zone.</param>
/// <param name="TimeText">The time of day, as shown.</param>
/// <param name="Outcome">How the backup that took it ended.</param>
/// <param name="OutcomeText">The outcome, as shown.</param>
/// <param name="Size">The bytes the backup added to the repository: what this snapshot costs on top of the ones before it.</param>
/// <param name="SizeText">The size, as shown.</param>
/// <param name="PlanName">The plan it was taken for; empty for a manual backup.</param>
/// <param name="Paths">The sources it was taken of, fully qualified; each is a top-level entry of the snapshot.</param>
public sealed record TimelineSnapshot(
    string Id,
    DateTimeOffset Time,
    string TimeText,
    SnapshotOutcome Outcome,
    string OutcomeText,
    long Size,
    string SizeText,
    string PlanName,
    IReadOnlyList<string> Paths)
{
    /// <summary>What a screen reader says for it: time, outcome, size and plan.</summary>
    public string Description => string.Join(", ", new[] { TimeText, OutcomeText, SizeText, PlanName }.Where(part => part.Length > 0));
}

/// <summary>Sizes and times as the Restore screen shows them.</summary>
internal static class RestoreText
{
    private static readonly string[] Units = ["Restore_Size_KB", "Restore_Size_MB", "Restore_Size_GB", "Restore_Size_TB"];

    /// <summary>A byte count in the largest unit that keeps it at least 1 ("9 bytes", "1.5 MB").</summary>
    public static string Size(IStrings strings, long bytes)
    {
        if (bytes < 1024)
        {
            return strings.Format("Restore_Size_Bytes", bytes);
        }

        var value = (double)bytes;
        var unit = -1;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return strings.Format(Units[unit], value);
    }

    /// <summary>A time of day in the user's culture.</summary>
    public static string TimeOfDay(DateTimeOffset time) => time.ToString("t", CultureInfo.CurrentCulture);

    /// <summary>A date and time in the user's culture.</summary>
    public static string DateTime(DateTimeOffset time) => time.ToString("g", CultureInfo.CurrentCulture);

    /// <summary>"Today", "Yesterday" or the long date.</summary>
    public static string Day(IStrings strings, DateOnly day, DateOnly today) =>
        day == today ? strings.Text("Restore_Today")
        : day == today.AddDays(-1) ? strings.Text("Restore_Yesterday")
        : day.ToString("D", CultureInfo.CurrentCulture);

    public static string Outcome(IStrings strings, SnapshotOutcome outcome) => outcome switch
    {
        SnapshotOutcome.CompletedWithWarnings => strings.Text("Restore_Outcome_CompletedWithWarnings"),
        _ => strings.Text("Restore_Outcome_Succeeded"),
    };
}
