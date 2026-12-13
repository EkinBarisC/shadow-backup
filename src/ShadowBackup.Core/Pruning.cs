namespace ShadowBackup;

/// <summary>What Prune should do (docs/format.md §13.3).</summary>
public sealed record PruneRequest
{
    /// <summary>The default <see cref="WasteThreshold"/>: 10%.</summary>
    public const double DefaultWasteThreshold = 0.10;

    /// <summary>
    /// A partly used Pack is repacked only if the share of its blob bytes that no Snapshot references is above this
    /// (0 to 1). 0 repacks every pack with any unused blob; 1 never repacks. Default 10%.
    /// </summary>
    public double WasteThreshold { get; init; } = DefaultWasteThreshold;

    /// <summary>Only plan: report what would be freed and rewritten, without taking a lock or changing anything.</summary>
    public bool DryRun { get; init; }
}

/// <summary>What Prune removed and rewrote (or, for a dry run, would remove and rewrite).</summary>
/// <param name="Snapshots">Snapshots whose data was kept.</param>
/// <param name="Packs">Packs found, indexed or not.</param>
/// <param name="PacksDeleted">Indexed packs no Snapshot uses any blob of.</param>
/// <param name="PacksRepacked">Partly used packs whose used blobs were copied into new packs, then deleted.</param>
/// <param name="PacksWritten">New packs holding the repacked blobs.</param>
/// <param name="UnreferencedPacksDeleted">
/// Packs no index lists, left by an interrupted Run or Prune. Their size is not known without reading them, so they
/// are not counted in <see cref="BytesFreed"/>.
/// </param>
/// <param name="IndexFilesDeleted">Old index files replaced by the new one.</param>
/// <param name="BlobsUnused">Indexed blobs no Snapshot references (duplicates included).</param>
/// <param name="BytesRepacked">Stored bytes of the blobs copied into new packs.</param>
/// <param name="BytesFreed">Stored pack bytes removed, minus the bytes of the new packs.</param>
/// <param name="Duration">Wall-clock duration.</param>
public sealed record PruneSummary(
    int Snapshots,
    int Packs,
    int PacksDeleted,
    int PacksRepacked,
    int PacksWritten,
    int UnreferencedPacksDeleted,
    int IndexFilesDeleted,
    long BlobsUnused,
    long BytesRepacked,
    long BytesFreed,
    TimeSpan Duration);

/// <summary>The result of Prune.</summary>
/// <param name="Outcome">
/// Succeeded; Failed when the repository could not be read or written (see <see cref="Error"/>); Cancelled. A prune
/// that did not finish leaves every snapshot intact, and the next prune finishes the job; its summary counts are zero.
/// </param>
/// <param name="Summary">What was (or would be) removed and rewritten.</param>
/// <param name="DryRun">Whether nothing was changed.</param>
/// <param name="Warnings">Every warning of the run.</param>
public sealed record PruneResult(RunOutcome Outcome, PruneSummary Summary, bool DryRun, IReadOnlyList<RunWarning> Warnings)
{
    /// <summary>Why the prune Failed; <see langword="null"/> for any other outcome.</summary>
    public string? Error { get; init; }
}

/// <summary>The steps of a prune, in order (docs/format.md §13.3).</summary>
public enum PrunePhase
{
    /// <summary>Reading every snapshot's trees to find the blobs still in use.</summary>
    Mark,

    /// <summary>Working out which packs to delete and which to repack.</summary>
    Plan,

    /// <summary>Writing the still-used blobs of wasteful packs into new packs.</summary>
    Repack,

    /// <summary>Writing the one index file that supersedes all the others.</summary>
    Reindex,

    /// <summary>Deleting superseded index files and packs nothing uses any more.</summary>
    Delete,
}

/// <summary>Prune progress.</summary>
/// <param name="Phase">The current step.</param>
/// <param name="Done">Trees read, packs written or files deleted so far in this step; 0 while planning or reindexing.</param>
/// <param name="Total">
/// How many there are in this step; <see langword="null"/> while marking, where it is not known up front, and while planning
/// or reindexing, which are reported once as they start.
/// </param>
public sealed record PruneProgress(PrunePhase Phase, int Done, int? Total);
