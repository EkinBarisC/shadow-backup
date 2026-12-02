using System.Globalization;

using ShadowBackup.Retention;

namespace ShadowBackup.Tests;

/// <summary>The GFS retention evaluator against fixed timelines (times in UTC unless a test says otherwise).</summary>
public sealed class RetentionEvaluatorTests
{
    private static readonly RetentionPolicy Nothing = new()
    {
        KeepLast = 0,
        KeepHourly = 0,
        KeepDaily = 0,
        KeepWeekly = 0,
        KeepMonthly = 0,
        KeepYearly = 0,
    };

    [Fact]
    public void Keep_last_keeps_the_newest_snapshots()
    {
        var snapshots = Timeline("2026-12-01T10:00", "2026-12-01T11:00", "2026-12-01T12:00", "2026-12-01T13:00", "2026-12-01T14:00");

        var kept = Kept(snapshots, Nothing with { KeepLast = 3 });

        Assert.Equal(["2026-12-01T12:00", "2026-12-01T13:00", "2026-12-01T14:00"], kept);
    }

    [Fact]
    public void The_default_policy_is_24_hourly_30_daily_12_weekly_60_monthly_and_unlimited_yearly()
    {
        var policy = RetentionPolicy.Default;

        Assert.Equal((0, 24, 30, 12, 60, (int?)null), (policy.KeepLast, policy.KeepHourly, policy.KeepDaily, policy.KeepWeekly, policy.KeepMonthly, policy.KeepYearly));
    }

    [Fact]
    public void The_default_policy_thins_three_days_of_hourly_snapshots_to_the_last_day_plus_one_per_older_day()
    {
        var start = new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);
        var snapshots = Enumerable.Range(0, 72).Select(hour => Snapshot(Format(start.AddHours(hour)), hour)).ToList();

        var kept = Kept(snapshots, RetentionPolicy.Default);

        // 24 hourly (all of Dec 2), plus the newest of Nov 30 and Dec 1 for the daily rule.
        Assert.Equal(26, kept.Count);
        Assert.Equal(["2026-11-30T23:00", "2026-12-01T23:00", "2026-12-02T00:00"], kept.Take(3));
        Assert.Equal("2026-12-02T23:00", kept[^1]);
    }

    [Fact]
    public void Each_period_rule_keeps_the_newest_snapshot_of_each_recent_period()
    {
        var snapshots = Timeline("2026-12-01T08:10", "2026-12-01T08:50", "2026-12-01T09:20", "2026-12-01T10:05", "2026-12-01T10:40");

        Assert.Equal(["2026-12-01T09:20", "2026-12-01T10:40"], Kept(snapshots, Nothing with { KeepHourly = 2 }));
        Assert.Equal(["2026-12-01T10:40"], Kept(snapshots, Nothing with { KeepDaily = 5 }));
    }

    [Fact]
    public void Periods_without_snapshots_do_not_count()
    {
        var snapshots = Timeline("2026-01-01T12:00", "2026-03-15T12:00", "2026-11-30T12:00");

        Assert.Equal(["2026-01-01T12:00", "2026-03-15T12:00", "2026-11-30T12:00"], Kept(snapshots, Nothing with { KeepDaily = 3 }));
    }

    [Fact]
    public void Weeks_are_iso_weeks_starting_on_monday()
    {
        // Sat 28 Nov and Sun 29 Nov 2026 share a week; Mon 30 Nov starts the next one.
        var snapshots = Timeline("2026-11-28T12:00", "2026-11-29T12:00", "2026-11-30T12:00");

        Assert.Equal(["2026-11-29T12:00", "2026-11-30T12:00"], Kept(snapshots, Nothing with { KeepWeekly = 5 }));
    }

    [Fact]
    public void Monthly_and_unlimited_yearly_keep_recent_months_and_one_snapshot_per_older_year()
    {
        var start = new DateTimeOffset(2023, 1, 10, 12, 0, 0, TimeSpan.Zero);
        var snapshots = Enumerable.Range(0, 48).Select(month => Snapshot(Format(start.AddMonths(month)), month)).ToList();

        var kept = Kept(snapshots, Nothing with { KeepMonthly = 12, KeepYearly = null });

        Assert.Equal(
            ["2023-12-10T12:00", "2024-12-10T12:00", "2025-12-10T12:00", .. Enumerable.Range(1, 12).Select(m => $"2026-{m:00}-10T12:00")],
            kept);
    }

    [Fact]
    public void A_decision_names_every_rule_that_keeps_the_snapshot()
    {
        var snapshots = Timeline("2026-11-30T12:00", "2026-12-01T09:00", "2026-12-01T10:00");

        var decisions = RetentionEvaluator.Evaluate(snapshots, Nothing with { KeepLast = 1, KeepHourly = 2, KeepDaily = 2 }, TimeZoneInfo.Utc)
            .Single().Decisions;

        Assert.Equal([KeepReasons.Daily, KeepReasons.Hourly, KeepReasons.Last | KeepReasons.Hourly | KeepReasons.Daily], decisions.Select(d => d.Reasons));
    }

    [Fact]
    public void Periods_follow_the_given_time_zone()
    {
        // 21:30 and 23:30 UTC on 1 June are 23:30 on 1 June and 01:30 on 2 June at UTC+2.
        var snapshots = Timeline("2026-06-01T21:30", "2026-06-01T23:30");
        var plusTwo = TimeZoneInfo.CreateCustomTimeZone("UTC+2", TimeSpan.FromHours(2), "UTC+2", "UTC+2");

        Assert.Equal(["2026-06-01T23:30"], Kept(snapshots, Nothing with { KeepDaily = 2 }));
        Assert.Equal(["2026-06-01T21:30", "2026-06-01T23:30"], Kept(snapshots, Nothing with { KeepDaily = 2 }, plusTwo));
    }

    [Fact]
    public void Plans_and_path_groups_are_thinned_separately()
    {
        var work = new SnapshotPlan(Guid.NewGuid(), "Work");
        var snapshots = new List<SnapshotInfo>
        {
            Snapshot("2026-12-01T08:00", 1, plan: work),
            Snapshot("2026-12-01T09:00", 2, plan: work with { Name = "Work (renamed)" }, paths: [@"D:\Other"]),
            Snapshot("2026-12-01T08:30", 3),
            Snapshot("2026-12-01T09:30", 4),
            Snapshot("2026-12-01T08:45", 5, paths: [@"C:\Photos"]),
            Snapshot("2026-12-01T08:50", 6, host: "LAPTOP"),
            Snapshot("2026-12-01T09:50", 7, host: "laptop", paths: [@"c:\users\me\documents"]),
        };

        var groups = RetentionEvaluator.Evaluate(snapshots, Nothing with { KeepLast = 1 }, TimeZoneInfo.Utc);

        Assert.Equal(4, groups.Count);
        Assert.Equal(["2026-12-01T09:00", "2026-12-01T09:30", "2026-12-01T08:45", "2026-12-01T09:50"], Kept(snapshots, Nothing with { KeepLast = 1 }));
        var plan = groups[0];
        Assert.Equal(work with { Name = "Work (renamed)" }, plan.Plan);
        Assert.Null(plan.Host);
        Assert.Equal("PC", groups[1].Host);
        Assert.Equal([@"C:\Users\me\Documents"], groups[1].Paths);
        Assert.Null(groups[1].Plan);
    }

    [Fact]
    public void A_policy_that_keeps_nothing_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => RetentionEvaluator.Evaluate([], Nothing, TimeZoneInfo.Utc));
        Assert.Throws<ArgumentException>(() => RetentionEvaluator.Evaluate([], Nothing with { KeepDaily = -1 }, TimeZoneInfo.Utc));
    }

    private static List<SnapshotInfo> Timeline(params string[] times) =>
        [.. times.Select((time, i) => Snapshot(time, id: i))];

    private static SnapshotInfo Snapshot(string time, int id, string host = "PC", string[]? paths = null, SnapshotPlan? plan = null) =>
        new(
            Id: id.ToString("x64", CultureInfo.InvariantCulture),
            Time: DateTimeOffset.ParseExact(time, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
            Parent: null,
            Host: host,
            Plan: plan,
            Paths: paths ?? [@"C:\Users\me\Documents"],
            Tags: [],
            Outcome: RunOutcome.Succeeded,
            Summary: new BackupSummary(0, 0, 0, 0, 0, TimeSpan.Zero));

    private static string Format(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);

    private static List<string> Kept(IReadOnlyList<SnapshotInfo> snapshots, RetentionPolicy policy, TimeZoneInfo? zone = null) =>
        [.. RetentionEvaluator.Evaluate(snapshots, policy, zone ?? TimeZoneInfo.Utc)
            .SelectMany(group => group.Decisions)
            .Where(decision => decision.Keep)
            .Select(decision => Format(decision.Snapshot.Time))];
}
