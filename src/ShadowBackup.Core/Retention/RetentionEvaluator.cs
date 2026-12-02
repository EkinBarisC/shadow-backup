using System.Globalization;

namespace ShadowBackup.Retention;

/// <summary>
/// Applies a GFS <see cref="RetentionPolicy"/> to snapshots (docs/format.md §13.2). Pure: no IO, no clock; the time
/// zone that defines hours, days, weeks, months and years is passed in.
/// </summary>
internal static class RetentionEvaluator
{
    /// <summary>Groups the snapshots (by plan, else by host and paths) and decides, per group, which to keep.</summary>
    public static IReadOnlyList<RetentionGroup> Evaluate(IEnumerable<SnapshotInfo> snapshots, RetentionPolicy policy, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(zone);
        policy.Validate();

        return [.. snapshots
            .OrderBy(snapshot => snapshot.Time)
            .ThenBy(snapshot => snapshot.Id, StringComparer.Ordinal)
            .GroupBy(GroupKey, StringComparer.Ordinal)
            .Select(group => EvaluateGroup([.. group], policy, zone))];
    }

    private static RetentionGroup EvaluateGroup(List<SnapshotInfo> oldestFirst, RetentionPolicy policy, TimeZoneInfo zone)
    {
        var newest = oldestFirst[^1];
        var rules = new List<Rule>
        {
            new(KeepReasons.Hourly, policy.KeepHourly, local => (((local.Year * 100L) + local.Month) * 100 + local.Day) * 100 + local.Hour),
            new(KeepReasons.Daily, policy.KeepDaily, local => ((local.Year * 100L) + local.Month) * 100 + local.Day),
            new(KeepReasons.Weekly, policy.KeepWeekly, local => (ISOWeek.GetYear(local) * 100L) + ISOWeek.GetWeekOfYear(local)),
            new(KeepReasons.Monthly, policy.KeepMonthly, local => (local.Year * 100L) + local.Month),
            new(KeepReasons.Yearly, policy.KeepYearly, local => local.Year),
        };

        var reasons = new KeepReasons[oldestFirst.Count];
        var position = 0;
        for (var i = oldestFirst.Count - 1; i >= 0; i--, position++)
        {
            if (policy.KeepLast is null || position < policy.KeepLast)
            {
                reasons[i] |= KeepReasons.Last;
            }

            var local = TimeZoneInfo.ConvertTime(oldestFirst[i].Time, zone).DateTime;
            foreach (var rule in rules)
            {
                if (rule.TryKeep(local))
                {
                    reasons[i] |= rule.Reason;
                }
            }
        }

        var decisions = oldestFirst.Select((snapshot, i) => new RetentionDecision(snapshot, reasons[i])).ToList();
        return newest.Plan is { } plan
            ? new RetentionGroup(plan, null, [], decisions)
            : new RetentionGroup(null, newest.Host, newest.Paths, decisions);
    }

    /// <summary>Plan snapshots group by plan ID; manual ones by host and the set of source paths, both case-insensitive.</summary>
    private static string GroupKey(SnapshotInfo snapshot) =>
        snapshot.Plan is { } plan
            ? "plan:" + plan.Id.ToString("N")
            : "paths:" + snapshot.Host.ToUpperInvariant() + "\n" + string.Join('\n', snapshot.Paths.Select(path => path.ToUpperInvariant()).Order(StringComparer.Ordinal));

    /// <summary>One period rule, fed snapshots newest first: keeps the first snapshot of each new period until its count runs out.</summary>
    private sealed class Rule(KeepReasons reason, int? count, Func<DateTime, long> period)
    {
        private int? _remaining = count;
        private long? _lastPeriod;

        public KeepReasons Reason => reason;

        public bool TryKeep(DateTime local)
        {
            if (_remaining == 0)
            {
                return false;
            }

            var current = period(local);
            if (current == _lastPeriod)
            {
                return false;
            }

            _lastPeriod = current;
            _remaining--;
            return true;
        }
    }
}
