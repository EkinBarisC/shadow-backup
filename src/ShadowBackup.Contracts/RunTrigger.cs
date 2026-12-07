namespace ShadowBackup.Contracts;

/// <summary>What <see cref="RunInfo.Trigger"/> says started a run (shown in run history): the service writes these, clients act on them.</summary>
public static class RunTrigger
{
    /// <summary>A client asked for it (<c>Runs.Backup</c>, <c>Plans.Run</c>, any manual run).</summary>
    public const string Manual = "manual";

    /// <summary>A plan's trigger or a repository's maintenance schedule started it on time.</summary>
    public const string Schedule = "schedule";

    /// <summary>It came due while the PC was off or asleep.</summary>
    public const string CatchUp = "catch-up";

    /// <summary>Its destination's disk being connected started it.</summary>
    public const string DriveConnect = "drive-connect";

    /// <summary>The forget that applies a plan's retention policy after a backup of the plan that Succeeded.</summary>
    public const string Retention = "retention";
}
