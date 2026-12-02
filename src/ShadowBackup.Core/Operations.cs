namespace ShadowBackup;

/// <summary>How a Run ended (CONTEXT.md).</summary>
public enum RunOutcome
{
    Succeeded,
    CompletedWithWarnings,
    Failed,
    Cancelled,
}

/// <summary>A non-fatal problem recorded against a Run. Warnings are never silent.</summary>
/// <param name="Path">The affected path, if any.</param>
/// <param name="Message">What went wrong.</param>
public sealed record RunWarning(string? Path, string Message);

/// <summary>What to back up.</summary>
/// <param name="Sources">Folders or files. Each becomes a top-level entry of the Snapshot, named after its last path segment.</param>
public sealed record BackupRequest(IReadOnlyList<string> Sources)
{
    /// <summary>Free-form labels stored with the Snapshot.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>The Plan this backup runs for, recorded in the Snapshot; <see langword="null"/> for a manual backup.</summary>
    public SnapshotPlan? Plan { get; init; }
}

/// <summary>The numbers recorded in a Snapshot's summary.</summary>
/// <param name="Files">Files stored in the Snapshot.</param>
/// <param name="Dirs">Folders stored in the Snapshot, including the sources themselves.</param>
/// <param name="BytesRead">Bytes of file content read from the sources.</param>
/// <param name="BytesAdded">Bytes this run added to the Repository (packs and index files); unchanged or duplicate content adds nothing.</param>
/// <param name="Warnings">Number of warnings.</param>
/// <param name="Duration">Wall-clock duration of the run.</param>
public sealed record BackupSummary(long Files, long Dirs, long BytesRead, long BytesAdded, int Warnings, TimeSpan Duration);

/// <summary>The result of a backup Run that produced a Snapshot.</summary>
/// <param name="Outcome">Succeeded, or CompletedWithWarnings when some sources could not be read.</param>
/// <param name="SnapshotId">ID of the new Snapshot.</param>
/// <param name="Summary">The numbers also recorded in the Snapshot.</param>
/// <param name="Warnings">Every warning of the run.</param>
public sealed record BackupResult(RunOutcome Outcome, string SnapshotId, BackupSummary Summary, IReadOnlyList<RunWarning> Warnings);

/// <summary>What to restore and where.</summary>
/// <param name="SnapshotId">A Snapshot ID, or a prefix of one that matches exactly one Snapshot.</param>
/// <param name="TargetPath">A folder that does not exist yet or is empty. Each top-level entry of the Snapshot is restored inside it.</param>
public sealed record RestoreRequest(string SnapshotId, string TargetPath);

/// <param name="Files">Files restored.</param>
/// <param name="Dirs">Folders restored.</param>
/// <param name="BytesWritten">Bytes of file content written.</param>
/// <param name="Duration">Wall-clock duration of the restore.</param>
public sealed record RestoreSummary(long Files, long Dirs, long BytesWritten, TimeSpan Duration);

/// <summary>The result of a restore.</summary>
/// <param name="Outcome">How the restore ended.</param>
/// <param name="SnapshotId">The full ID of the restored Snapshot.</param>
/// <param name="Summary">What was written.</param>
/// <param name="Warnings">Every warning of the restore.</param>
public sealed record RestoreResult(RunOutcome Outcome, string SnapshotId, RestoreSummary Summary, IReadOnlyList<RunWarning> Warnings);

/// <summary>
/// What to Verify. The structural check always runs: every file's name matches the SHA-256 of its contents, index and
/// packs agree, and every blob a Snapshot references is indexed. <see cref="ReadData"/> adds the data check.
/// </summary>
public sealed record VerifyRequest
{
    /// <summary>Also decrypt and authenticate the blobs of every pack (or of a sample, see <see cref="ReadDataSubset"/>) and recompute their Blob IDs.</summary>
    public bool ReadData { get; init; }

    /// <summary>The share of packs whose blobs the data check reads, chosen at random: above 0, at most 1 (all of them).</summary>
    public double ReadDataSubset { get; init; } = 1.0;
}

/// <summary>A file or folder of a Snapshot that a problem puts at risk.</summary>
/// <param name="SnapshotId">The affected Snapshot.</param>
/// <param name="Path">The path inside the Snapshot (top-level entry first); <see langword="null"/> when the whole Snapshot is affected.</param>
public sealed record VerifyAffected(string SnapshotId, string? Path);

/// <summary>Damage that Verify found.</summary>
/// <param name="Subject">The damaged object: a repository file name (for example <c>data/ab/ab12…</c>) or <c>blob &lt;id&gt;</c>.</param>
/// <param name="Message">What is wrong with it.</param>
/// <param name="Affected">The Snapshots and files it puts at risk; empty when no Snapshot depends on it.</param>
public sealed record VerifyProblem(string Subject, string Message, IReadOnlyList<VerifyAffected> Affected);

/// <param name="Snapshots">Snapshot files checked.</param>
/// <param name="IndexFiles">Index files checked.</param>
/// <param name="Packs">Indexed packs checked against their content hash and header.</param>
/// <param name="PacksDataRead">Packs whose blobs were all decrypted and authenticated.</param>
/// <param name="BlobsRead">Blobs decrypted and authenticated (data check plus every tree blob).</param>
/// <param name="UnreferencedPacks">Packs no index lists, left by an interrupted run; prune removes them.</param>
/// <param name="Duration">Wall-clock duration.</param>
public sealed record VerifySummary(int Snapshots, int IndexFiles, int Packs, int PacksDataRead, long BlobsRead, int UnreferencedPacks, TimeSpan Duration);

/// <summary>The result of Verify. Verify never writes to the Repository.</summary>
/// <param name="Problems">Every problem found; empty for an intact Repository.</param>
/// <param name="Summary">What was checked.</param>
public sealed record VerifyResult(IReadOnlyList<VerifyProblem> Problems, VerifySummary Summary)
{
    /// <summary>Whether Verify found no problem.</summary>
    public bool IsIntact => Problems.Count == 0;
}
