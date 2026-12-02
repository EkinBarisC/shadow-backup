using ShadowBackup.Service.State;

namespace ShadowBackup.Service.Scheduling;

/// <summary>
/// When a plan's triggers next come due (ADR 0015). Pure: the caller passes the current time and the local time zone,
/// so tests decide both.
/// </summary>
/// <remarks>
/// <para>
/// Interval triggers count real (UTC) time from when the schedule last came due. Daily and weekly triggers name a local
/// time, resolved through <see cref="TimeZoneInfo"/>: a time that does not exist on a spring-forward day comes due as
/// late as the gap is long (02:30 becomes 03:30), and a time that exists twice on a fall-back day comes due at the first
/// of the two only.
/// </para>
/// <para>
/// A schedule that last came due long ago is due at once (catch-up), and then counts from that run, so any number of
/// missed slots make one run. When the clock was set back, a trigger whose next time is more than one period away is
/// counted from the new current time instead, so the next run is never postponed by the clock change.
/// </para>
/// </remarks>
internal static class TriggerSchedule
{
    /// <summary>Slack for a period's length: a local day is 23 or 25 hours long on a daylight saving change.</summary>
    private static readonly TimeSpan PeriodSlack = TimeSpan.FromHours(1);

    /// <summary>
    /// The earliest time one of <paramref name="triggers"/> comes due after <paramref name="lastDue"/> (when the
    /// schedule last came due, or when the triggers were saved), as seen at <paramref name="now"/>. At or before
    /// <paramref name="now"/> means a run is due. <see langword="null"/> when no trigger is time-based.
    /// </summary>
    public static DateTimeOffset? NextDue(IEnumerable<PlanTriggerRecord> triggers, DateTimeOffset lastDue, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(triggers);
        ArgumentNullException.ThrowIfNull(zone);
        DateTimeOffset? earliest = null;
        foreach (var trigger in triggers)
        {
            if (NextDue(trigger, lastDue, zone) is not { } next)
            {
                continue;
            }

            // The clock went back: count from now rather than wait out the time it went back by.
            if (next - now > Period(trigger) + PeriodSlack)
            {
                next = NextDue(trigger, now, zone)!.Value;
            }

            if (earliest is null || next < earliest)
            {
                earliest = next;
            }
        }

        return earliest;
    }

    /// <summary>
    /// The time the triggers should count from at <paramref name="now"/>: <paramref name="lastDue"/>, unless the clock
    /// was set back so far that a trigger's next time is more than one period away, in which case the schedule counts
    /// from <paramref name="now"/> (so its next time, by the new clock, comes due).
    /// </summary>
    public static DateTimeOffset CountFrom(IEnumerable<PlanTriggerRecord> triggers, DateTimeOffset lastDue, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(triggers);
        ArgumentNullException.ThrowIfNull(zone);
        return lastDue > now && triggers.Any(t => NextDue(t, lastDue, zone) is { } next && next - now > Period(t) + PeriodSlack) ? now : lastDue;
    }

    /// <summary>The first time <paramref name="trigger"/> comes due strictly after <paramref name="after"/>; <see langword="null"/> if never by time.</summary>
    private static DateTimeOffset? NextDue(PlanTriggerRecord trigger, DateTimeOffset after, TimeZoneInfo zone) => trigger.Kind switch
    {
        TriggerKindValue.Interval => after + TimeSpan.FromMinutes(trigger.IntervalMinutes ?? throw Corrupt(trigger)),
        TriggerKindValue.Daily => NextLocal(after, trigger.MinuteOfDay ?? throw Corrupt(trigger), WeekdaysValue.Monday | WeekdaysValue.Tuesday | WeekdaysValue.Wednesday | WeekdaysValue.Thursday | WeekdaysValue.Friday | WeekdaysValue.Saturday | WeekdaysValue.Sunday, zone),
        TriggerKindValue.Weekly => NextLocal(after, trigger.MinuteOfDay ?? throw Corrupt(trigger), trigger.Days ?? throw Corrupt(trigger), zone),
        _ => null,
    };

    private static DateTimeOffset NextLocal(DateTimeOffset after, int minuteOfDay, WeekdaysValue days, TimeZoneInfo zone)
    {
        // Start a day early: the local date of "after" may already be past a time that resolves later in UTC.
        var date = TimeZoneInfo.ConvertTime(after, zone).Date.AddDays(-1);
        for (var i = 0; i < 9; i++, date = date.AddDays(1))
        {
            if (!days.HasFlag(Flag(date.DayOfWeek)))
            {
                continue;
            }

            var due = Resolve(date.AddMinutes(minuteOfDay), zone);
            if (due > after)
            {
                return due;
            }
        }

        throw new InvalidOperationException("A weekly trigger without days cannot come due.");
    }

    /// <summary>The instant a local wall-clock time names: the first of two, or shifted past a gap.</summary>
    private static DateTimeOffset Resolve(DateTime local, TimeZoneInfo zone)
    {
        TimeSpan offset;
        if (zone.IsAmbiguousTime(local))
        {
            // The larger offset is the earlier instant: the first time the clock shows it.
            offset = zone.GetAmbiguousTimeOffsets(local).Max();
        }
        else if (zone.IsInvalidTime(local))
        {
            // The offset in force before the gap puts the instant after it, as late as the gap is long.
            offset = zone.GetUtcOffset(local.AddDays(-1));
        }
        else
        {
            offset = zone.GetUtcOffset(local);
        }

        return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), offset).ToUniversalTime();
    }

    private static TimeSpan Period(PlanTriggerRecord trigger) => trigger.Kind switch
    {
        TriggerKindValue.Interval => TimeSpan.FromMinutes(trigger.IntervalMinutes ?? 0),
        TriggerKindValue.Daily => TimeSpan.FromDays(1),
        _ => TimeSpan.FromDays(7),
    };

    private static WeekdaysValue Flag(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => WeekdaysValue.Monday,
        DayOfWeek.Tuesday => WeekdaysValue.Tuesday,
        DayOfWeek.Wednesday => WeekdaysValue.Wednesday,
        DayOfWeek.Thursday => WeekdaysValue.Thursday,
        DayOfWeek.Friday => WeekdaysValue.Friday,
        DayOfWeek.Saturday => WeekdaysValue.Saturday,
        _ => WeekdaysValue.Sunday,
    };

    private static InvalidOperationException Corrupt(PlanTriggerRecord trigger) =>
        new($"Trigger {trigger.Id} of plan {trigger.PlanId} is missing the settings of a {trigger.Kind} trigger.");
}
