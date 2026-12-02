namespace ShadowBackup;

/// <summary>
/// A GFS Retention policy (CONTEXT.md): which Snapshots of one group to keep. Each count is a number of periods, or
/// <see langword="null"/> for unlimited; 0 turns a rule off. A snapshot is kept if any rule keeps it.
/// </summary>
/// <remarks>
/// A period rule keeps the newest snapshot of each of the most recent N periods (hours, days, ISO weeks, months, years)
/// that have a snapshot, in the evaluation time zone. Periods without snapshots do not count, so a gap in backups never
/// thins out older history.
/// </remarks>
public sealed record RetentionPolicy
{
    /// <summary>The newest N snapshots are always kept. Default 0.</summary>
    public int? KeepLast { get; init; } = 0;

    /// <summary>Hourly periods to keep. Default 24.</summary>
    public int? KeepHourly { get; init; } = 24;

    /// <summary>Daily periods to keep. Default 30.</summary>
    public int? KeepDaily { get; init; } = 30;

    /// <summary>Weekly (ISO week, Monday first) periods to keep. Default 12.</summary>
    public int? KeepWeekly { get; init; } = 12;

    /// <summary>Monthly periods to keep. Default 60.</summary>
    public int? KeepMonthly { get; init; } = 60;

    /// <summary>Yearly periods to keep. Default unlimited.</summary>
    public int? KeepYearly { get; init; }

    /// <summary>The defaults of ADR 0015: 24 hourly, 30 daily, 12 weekly, 60 monthly, unlimited yearly.</summary>
    public static RetentionPolicy Default { get; } = new();

    /// <summary>Throws unless every count is null or non-negative and at least one rule keeps something.</summary>
    /// <exception cref="ArgumentException">The policy is invalid or would keep nothing.</exception>
    public void Validate()
    {
        int?[] counts = [KeepLast, KeepHourly, KeepDaily, KeepWeekly, KeepMonthly, KeepYearly];
        if (counts.Any(count => count < 0))
        {
            throw new ArgumentException("Retention counts must not be negative.");
        }

        if (counts.All(count => count == 0))
        {
            throw new ArgumentException("A retention policy must keep at least one snapshot.");
        }
    }
}

/// <summary>Why a Snapshot is kept: the rules that keep it.</summary>
[Flags]
public enum KeepReasons
{
    None = 0,
    Last = 1,
    Hourly = 2,
    Daily = 4,
    Weekly = 8,
    Monthly = 16,
    Yearly = 32,
}

/// <summary>Whether one Snapshot is kept or removed, and why it is kept.</summary>
/// <param name="Snapshot">The snapshot.</param>
/// <param name="Reasons">The rules that keep it; <see cref="KeepReasons.None"/> if it is removed.</param>
public sealed record RetentionDecision(SnapshotInfo Snapshot, KeepReasons Reasons)
{
    /// <summary>True if any rule keeps the snapshot.</summary>
    public bool Keep => Reasons != KeepReasons.None;
}

/// <summary>
/// Snapshots that retention thins out together: those of one Plan, or, for manual backups, those of one host with the
/// same source paths. Unrelated groups never thin each other out.
/// </summary>
/// <param name="Plan">The plan (with its newest name) for a plan group; <see langword="null"/> for a path group.</param>
/// <param name="Host">The host of a path group; <see langword="null"/> for a plan group.</param>
/// <param name="Paths">The source paths of a path group; empty for a plan group.</param>
/// <param name="Decisions">One decision per snapshot of the group, oldest first.</param>
public sealed record RetentionGroup(SnapshotPlan? Plan, string? Host, IReadOnlyList<string> Paths, IReadOnlyList<RetentionDecision> Decisions);

/// <summary>Forget progress, reported after each snapshot file it deletes.</summary>
/// <param name="SnapshotsToDelete">Snapshots the policy removes.</param>
/// <param name="SnapshotsDeleted">Snapshots deleted so far.</param>
public sealed record ForgetProgress(int SnapshotsToDelete, int SnapshotsDeleted);

/// <summary>What Forget should do.</summary>
/// <param name="Policy">The retention policy applied to each group.</param>
public sealed record ForgetRequest(RetentionPolicy Policy)
{
    /// <summary>Only snapshots matching this filter are considered; the others are left alone. Null considers all.</summary>
    public SnapshotFilter? Filter { get; init; }

    /// <summary>Evaluate the policy and report, but delete nothing.</summary>
    public bool DryRun { get; init; }
}

/// <summary>The result of Forget: the decision for every considered snapshot, by group.</summary>
/// <param name="Outcome">
/// Succeeded; Failed when a snapshot could not be deleted (see <see cref="Error"/>); Cancelled. After Failed or
/// Cancelled some snapshots the policy removes may still exist: run forget again.
/// </param>
/// <param name="Groups">The groups, in the order of their oldest snapshot.</param>
/// <param name="DryRun">True if nothing was deleted.</param>
/// <param name="Warnings">Every warning of the run.</param>
public sealed record ForgetResult(RunOutcome Outcome, IReadOnlyList<RetentionGroup> Groups, bool DryRun, IReadOnlyList<RunWarning> Warnings)
{
    /// <summary>Why the forget Failed; <see langword="null"/> for any other outcome.</summary>
    public string? Error { get; init; }

    /// <summary>Snapshots kept.</summary>
    public int Kept => Groups.Sum(group => group.Decisions.Count(decision => decision.Keep));

    /// <summary>Snapshots removed (or that would be removed, in a dry run).</summary>
    public int Removed => Groups.Sum(group => group.Decisions.Count(decision => !decision.Keep));
}
