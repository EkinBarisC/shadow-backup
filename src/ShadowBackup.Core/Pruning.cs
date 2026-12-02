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
/// <param name="Summary">What was (or would be) removed and rewritten.</param>
/// <param name="DryRun">Whether nothing was changed.</param>
public sealed record PruneResult(PruneSummary Summary, bool DryRun);
