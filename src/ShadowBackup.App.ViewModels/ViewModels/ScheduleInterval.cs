using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// How often a plan's schedule promises a backup: the shortest interval across its time triggers, each trigger's
/// interval being the longest wait between two of its runs.
/// </summary>
internal static class ScheduleInterval
{
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    /// <summary>
    /// The shortest interval among the plan's time triggers (an interval's period, a day for daily, the longest gap
    /// between the days of a weekly one); <see langword="null"/> with no time trigger (drive-connect or manual only).
    /// </summary>
    internal static TimeSpan? Of(PlanDefinition definition)
    {
        var intervals = definition.Triggers
            .Select(trigger => trigger.KindCase switch
            {
                PlanTrigger.KindOneofCase.Interval => trigger.Interval.Every.ToTimeSpan(),
                PlanTrigger.KindOneofCase.Daily => TimeSpan.FromDays(1),
                PlanTrigger.KindOneofCase.Weekly => LongestGap(trigger.Weekly.Days),
                _ => (TimeSpan?)null,
            })
            .OfType<TimeSpan>()
            .ToList();
        return intervals.Count == 0 ? null : intervals.Min();
    }

    /// <summary>The longest wait from one of <paramref name="days"/> to the next, around the week.</summary>
    private static TimeSpan LongestGap(IEnumerable<Weekday> days)
    {
        var sorted = days.Select(day => (int)day).Distinct().Order().ToList();
        if (sorted.Count < 2)
        {
            return Week;
        }

        var gaps = sorted.Zip(sorted.Skip(1), (from, to) => to - from).Append(sorted[0] + 7 - sorted[^1]);
        return TimeSpan.FromDays(gaps.Max());
    }
}
