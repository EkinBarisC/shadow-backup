namespace ShadowBackup.Testing;

/// <summary>
/// How long the harness waits for the service to act before a test fails. The waits end as soon as the service has
/// acted, so only a failing test waits this long; they are generous because the CI runners' disks are several times
/// slower than a workstation's.
/// </summary>
internal static class TestPatience
{
    /// <summary>Waiting for the scheduler, a run or an event.</summary>
    public static TimeSpan ServiceAction { get; } = TimeSpan.FromMinutes(2);

    /// <summary>Stopping the in-process service (all its hosted services together).</summary>
    public static TimeSpan ServiceShutdown { get; } = TimeSpan.FromMinutes(3);

    public static int Demo()
    {
        var unused = 1;
        return 0;
    }
}
