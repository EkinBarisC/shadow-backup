using ShadowBackup.Format;

namespace ShadowBackup.Snapshots;

/// <summary>Maps stored snapshots to <see cref="SnapshotInfo"/> and applies <see cref="SnapshotFilter"/>.</summary>
internal static class SnapshotListing
{
    public static SnapshotInfo ToInfo(string id, SnapshotDocument snapshot)
    {
        var summary = snapshot.Summary;
        return new SnapshotInfo(
            id,
            snapshot.Time,
            snapshot.Parent,
            snapshot.Host,
            snapshot.Plan is { } plan ? new SnapshotPlan(plan.Id, plan.Name) : null,
            snapshot.Paths,
            snapshot.Tags,
            snapshot.Outcome == "completedWithWarnings" ? RunOutcome.CompletedWithWarnings : RunOutcome.Succeeded,
            new BackupSummary(
                summary.Files,
                summary.Dirs,
                summary.BytesRead,
                summary.BytesAdded,
                (int)Math.Min(summary.Warnings, int.MaxValue),
                TimeSpan.FromMilliseconds(summary.DurationMs)))
        {
            OwnerSid = snapshot.OwnerSid,
            ShadowCopy = snapshot.ShadowCopy == true,
            Tree = snapshot.Tree.Hex,
        };
    }

    public static bool Matches(SnapshotInfo snapshot, SnapshotFilter filter) =>
        filter.Paths.All(path => snapshot.Paths.Contains(NormalizePath(path), StringComparer.OrdinalIgnoreCase))
        && filter.Tags.All(tag => snapshot.Tags.Contains(tag, StringComparer.Ordinal))
        && (filter.Plan is null || MatchesPlan(snapshot.Plan, filter.Plan))
        && (filter.OwnerSid is null || string.Equals(snapshot.OwnerSid, filter.OwnerSid, StringComparison.OrdinalIgnoreCase));

    /// <summary>Source paths are stored as full paths without a trailing separator (except a drive root).</summary>
    private static string NormalizePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool MatchesPlan(SnapshotPlan? plan, string nameOrId) =>
        plan is not null
        && (Guid.TryParse(nameOrId, out var id) ? plan.Id == id : string.Equals(plan.Name, nameOrId, StringComparison.OrdinalIgnoreCase));
}
