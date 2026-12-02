using ShadowBackup.Service.Scheduling;
using ShadowBackup.Service.State;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// The pure scheduling rule (ADR 0015): when a plan's triggers next come due, counting from when its schedule last came
/// due, in a local time zone with daylight saving time, and after the clock was changed.
/// </summary>
public sealed class TriggerScheduleTests
{
    // Berlin: CET (+1) in winter, CEST (+2) from the last Sunday of March 02:00 to the last Sunday of October 03:00.
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time");

    [Fact]
    public void An_interval_trigger_comes_due_one_interval_after_the_schedule_last_came_due()
    {
        var lastDue = Utc(2026, 6, 1, 10, 0);

        var next = TriggerSchedule.NextDue([Every(90)], lastDue, now: Utc(2026, 6, 1, 10, 20), Berlin);

        Assert.Equal(Utc(2026, 6, 1, 11, 30), next);
    }

    [Fact]
    public void A_daily_trigger_comes_due_at_its_local_time_on_the_next_day_it_has_not_passed()
    {
        var before = TriggerSchedule.NextDue([Daily(21, 30)], Utc(2026, 6, 1, 8, 0), now: Utc(2026, 6, 1, 8, 0), Berlin);
        var after = TriggerSchedule.NextDue([Daily(21, 30)], Utc(2026, 6, 1, 19, 30), now: Utc(2026, 6, 1, 19, 30), Berlin);

        // 21:30 CEST is 19:30 UTC.
        Assert.Equal(Utc(2026, 6, 1, 19, 30), before);
        Assert.Equal(Utc(2026, 6, 2, 19, 30), after);
    }

    [Fact]
    public void A_weekly_trigger_comes_due_on_its_next_day_at_its_local_time()
    {
        // Monday 1 June 2026, 12:00 local; the trigger runs on Mondays and Fridays at 08:15.
        var next = TriggerSchedule.NextDue([Weekly(WeekdaysValue.Monday | WeekdaysValue.Friday, 8, 15)], Utc(2026, 6, 1, 10, 0), now: Utc(2026, 6, 1, 10, 0), Berlin);

        Assert.Equal(Utc(2026, 6, 5, 6, 15), next);
    }

    [Fact]
    public void The_earliest_of_several_triggers_decides()
    {
        var next = TriggerSchedule.NextDue([Daily(23, 0), Every(60), Weekly(WeekdaysValue.Tuesday, 1, 0)], Utc(2026, 6, 1, 10, 0), now: Utc(2026, 6, 1, 10, 0), Berlin);

        Assert.Equal(Utc(2026, 6, 1, 11, 0), next);
    }

    [Fact]
    public void A_plan_with_no_time_triggers_never_comes_due()
    {
        Assert.Null(TriggerSchedule.NextDue([new PlanTriggerRecord { Kind = TriggerKindValue.DriveConnect }], Utc(2026, 6, 1, 10, 0), Utc(2026, 6, 1, 10, 0), Berlin));
        Assert.Null(TriggerSchedule.NextDue([], Utc(2026, 6, 1, 10, 0), Utc(2026, 6, 1, 10, 0), Berlin));
    }

    [Fact]
    public void A_daily_trigger_runs_once_a_day_across_the_spring_and_autumn_daylight_saving_changes()
    {
        // 02:30 does not exist on 29 March 2026 (02:00 -> 03:00) and exists twice on 25 October 2026 (03:00 -> 02:00).
        var dueTimes = Walk(Daily(2, 30), from: Utc(2026, 3, 27, 12, 0), days: 4).Concat(Walk(Daily(2, 30), from: Utc(2026, 10, 23, 12, 0), days: 4)).ToList();

        Assert.Equal(
            [
                Utc(2026, 3, 28, 1, 30), // 02:30 CET
                Utc(2026, 3, 29, 1, 30), // 02:30 does not exist: 03:30 CEST, as late as the gap is long
                Utc(2026, 3, 30, 0, 30), // 02:30 CEST
                Utc(2026, 3, 31, 0, 30),
                Utc(2026, 10, 24, 0, 30), // 02:30 CEST
                Utc(2026, 10, 25, 0, 30), // the first of the two 02:30s only
                Utc(2026, 10, 26, 1, 30), // 02:30 CET
                Utc(2026, 10, 27, 1, 30),
            ],
            dueTimes);
    }

    [Fact]
    public void An_interval_trigger_keeps_its_interval_in_real_time_across_a_daylight_saving_change()
    {
        var dueTimes = Walk(Every(60), from: Utc(2026, 3, 29, 0, 0), days: 0, steps: 3).ToList();

        Assert.Equal([Utc(2026, 3, 29, 1, 0), Utc(2026, 3, 29, 2, 0), Utc(2026, 3, 29, 3, 0)], dueTimes);
    }

    [Fact]
    public void A_schedule_that_last_came_due_long_ago_is_due_now_once_and_then_counts_from_now()
    {
        var lastDue = Utc(2026, 6, 1, 19, 30);
        var now = Utc(2026, 6, 8, 9, 0); // a week later

        var overdue = TriggerSchedule.NextDue([Daily(21, 30)], lastDue, now, Berlin);
        var afterCatchUp = TriggerSchedule.NextDue([Daily(21, 30)], lastDue: now, now, Berlin);

        Assert.True(overdue <= now);
        Assert.Equal(Utc(2026, 6, 8, 19, 30), afterCatchUp);
    }

    [Fact]
    public void A_clock_set_back_does_not_postpone_the_next_run_by_more_than_one_period()
    {
        // The schedule last came due at 19:30 on 10 June; then the clock is set back three days.
        var lastDue = Utc(2026, 6, 10, 19, 30);
        var now = Utc(2026, 6, 7, 12, 0);

        var daily = TriggerSchedule.NextDue([Daily(21, 30)], lastDue, now, Berlin);
        var interval = TriggerSchedule.NextDue([Every(120)], lastDue, now, Berlin);

        Assert.Equal(Utc(2026, 6, 7, 19, 30), daily);
        Assert.Equal(Utc(2026, 6, 7, 14, 0), interval);
    }

    [Fact]
    public void A_clock_set_back_less_than_a_period_keeps_the_next_run_so_a_daily_run_is_not_repeated()
    {
        // It ran at 21:30 local; the clock goes back an hour, to before 21:30 again.
        var lastDue = Utc(2026, 6, 10, 19, 30);
        var now = Utc(2026, 6, 10, 18, 45);

        var next = TriggerSchedule.NextDue([Daily(21, 30)], lastDue, now, Berlin);

        Assert.Equal(Utc(2026, 6, 11, 19, 30), next);
    }

    [Fact]
    public void After_the_clock_is_set_back_far_the_schedule_counts_from_the_new_time_and_comes_due_by_it()
    {
        var lastDue = Utc(2026, 6, 10, 19, 30);
        var setBack = Utc(2026, 6, 7, 12, 0);

        var countFrom = TriggerSchedule.CountFrom([Daily(21, 30)], lastDue, setBack, Berlin);
        var later = Utc(2026, 6, 7, 19, 30);
        var dueThen = TriggerSchedule.NextDue([Daily(21, 30)], countFrom, later, Berlin);

        Assert.Equal(setBack, countFrom);
        Assert.True(dueThen <= later);
    }

    [Fact]
    public void After_the_clock_is_set_back_less_than_a_period_the_schedule_keeps_counting_from_its_last_due_time()
    {
        var lastDue = Utc(2026, 6, 10, 19, 30);

        Assert.Equal(lastDue, TriggerSchedule.CountFrom([Daily(21, 30)], lastDue, Utc(2026, 6, 10, 18, 45), Berlin));
        Assert.Equal(lastDue, TriggerSchedule.CountFrom([Daily(21, 30)], lastDue, Utc(2026, 6, 11, 8, 0), Berlin));
    }

    /// <summary>The due times one trigger produces from <paramref name="from"/>, as the scheduler walks them, each run on time.</summary>
    private static IEnumerable<DateTimeOffset> Walk(PlanTriggerRecord trigger, DateTimeOffset from, int days, int? steps = null)
    {
        var lastDue = from;
        for (var i = 0; i < (steps ?? days); i++)
        {
            var next = TriggerSchedule.NextDue([trigger], lastDue, now: lastDue, Berlin)!.Value;
            yield return next;
            lastDue = next;
        }
    }

    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute) => new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    private static PlanTriggerRecord Every(int minutes) => new() { Kind = TriggerKindValue.Interval, IntervalMinutes = minutes };

    private static PlanTriggerRecord Daily(int hour, int minute) => new() { Kind = TriggerKindValue.Daily, MinuteOfDay = (hour * 60) + minute };

    private static PlanTriggerRecord Weekly(WeekdaysValue days, int hour, int minute) =>
        new() { Kind = TriggerKindValue.Weekly, Days = days, MinuteOfDay = (hour * 60) + minute };
}
