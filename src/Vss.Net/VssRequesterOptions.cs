namespace Vss.Net;

/// <summary>Settings for a <see cref="VssRequester"/>.</summary>
public sealed record VssRequesterOptions
{
    /// <summary>
    /// Names this requester. Sets are recorded per name, so orphan cleanup only ever touches sets made under the same
    /// name, never another program's shadow copies. It becomes a folder name.
    /// </summary>
    public string Name { get; init; } = "Vss.Net";

    /// <summary>
    /// Where sets are recorded until they are deleted, in a subfolder per <see cref="Name"/>. Defaults to
    /// <c>%ProgramData%\Vss.Net</c>.
    /// </summary>
    public string? StateDirectory { get; init; }

    /// <summary>How often a pending VSS operation is polled for completion and cancellation.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// How long <see cref="VssRequester.CreateSnapshotSetAsync"/> keeps retrying while another shadow copy is being
    /// created (VSS takes one at a time, from any program) before it throws <see cref="VssSnapshotInProgressException"/>.
    /// <see cref="TimeSpan.Zero"/> never retries.
    /// </summary>
    public TimeSpan SnapshotInProgressWait { get; init; } = TimeSpan.FromMinutes(2);
}
