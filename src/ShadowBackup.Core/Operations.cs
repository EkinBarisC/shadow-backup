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
/// <param name="Message">What went wrong, in English.</param>
public sealed record RunWarning(string? Path, string Message)
{
    /// <summary>A warning with a stable <paramref name="code"/> (<see cref="WarningCodes"/>) and the values its message names.</summary>
    public RunWarning(string? path, string code, string message, params string[] args)
        : this(path, message)
    {
        Code = code;
        Args = args;
    }

    /// <summary>The warning's stable code (<see cref="WarningCodes"/>), so a client can show it in its own language; empty for none.</summary>
    public string Code { get; init; } = string.Empty;

    /// <summary>The values <see cref="Message"/> names (a path, an error), in the order the code's texts use them.</summary>
    public IReadOnlyList<string> Args { get; init; } = [];

    public bool Equals(RunWarning? other) =>
        other is not null && Path == other.Path && Message == other.Message && Code == other.Code && Args.SequenceEqual(other.Args);

    public override int GetHashCode() => HashCode.Combine(Path, Message, Code, Args.Count);
}

/// <summary>What to back up.</summary>
/// <param name="Sources">Folders or files. Each becomes a top-level entry of the Snapshot, named after its last path segment.</param>
public sealed record BackupRequest(IReadOnlyList<string> Sources)
{
    /// <summary>Free-form labels stored with the Snapshot.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>
    /// Patterns of paths never to back up, matched case-insensitively against full paths, for example <c>**\node_modules</c>.
    /// <c>*</c> matches within a path segment, <c>?</c> one character and <c>**</c> any number of segments; a pattern
    /// without a drive or leading separator matches at any depth. An excluded folder is skipped with all its contents.
    /// </summary>
    public IReadOnlyList<string> Excludes { get; init; } = [];

    /// <summary>
    /// Read every file even if it looks unchanged since the Parent snapshot, for users who do not trust timestamps.
    /// The Parent snapshot is still recorded.
    /// </summary>
    public bool ForceReread { get; init; }

    /// <summary>
    /// Also back up cloud placeholders whose content is not stored locally (OneDrive, Dropbox...), by reading them, which
    /// downloads them. Off by default: such placeholders are skipped with a warning (ADR 0014).
    /// </summary>
    public bool IncludeCloudOnlyFiles { get; init; }

    /// <summary>
    /// The Plan this backup runs for, recorded in the Snapshot; <see langword="null"/> for a manual backup.
    /// The Parent snapshot is the latest snapshot of this Plan.
    /// </summary>
    public SnapshotPlan? Plan { get; init; }

    /// <summary>
    /// The source view: for each source (as given in <see cref="Sources"/>), the path the run actually reads it from,
    /// such as the same folder inside a shadow copy. The Snapshot, its tree, warnings and progress always name the
    /// original paths. A source without an entry is read where it is. <see langword="null"/> reads every source live.
    /// </summary>
    public IReadOnlyDictionary<string, string>? SourceView { get; init; }

    /// <summary>
    /// Whether every source is read from a shadow copy (through <see cref="SourceView"/>); recorded in the Snapshot as
    /// <c>shadowCopy: true</c>. The caller that built the view decides it.
    /// </summary>
    public bool ShadowCopy { get; init; }

    /// <summary>
    /// The SID (string form) of the account the Snapshot belongs to, recorded as its <c>ownerSid</c>; the service sets
    /// the caller's or the plan owner's. <see langword="null"/> records no owner (offline mode).
    /// </summary>
    public string? OwnerSid { get; init; }

    /// <summary>
    /// Asked before each file, folder and link (the sources too) is read: <see langword="null"/> lets it be backed up,
    /// a reason refuses it. A refused entry (a folder with all its contents) is skipped with the reason as a warning.
    /// <see langword="null"/> reads everything the run can. It may be called from several threads at once.
    /// </summary>
    public Func<SourceEntry, RunWarning?>? ReadGate { get; init; }

    /// <summary>
    /// Warnings about the sources the caller found before the run, for example why they are not read from a shadow copy.
    /// They are recorded first and count like the run's own: the run ends Completed with warnings.
    /// </summary>
    public IReadOnlyList<RunWarning> SourceWarnings { get; init; } = [];
}

/// <summary>An entry a backup is about to read, as <see cref="BackupRequest.ReadGate"/> sees it.</summary>
/// <param name="Path">The original path, as the Snapshot records it.</param>
/// <param name="ReadPath">Where the run reads it (through <see cref="BackupRequest.SourceView"/>); the same as <paramref name="Path"/> for a live source.</param>
/// <param name="IsFolder">Whether it is a folder (refusing it skips everything in it).</param>
public sealed record SourceEntry(string Path, string ReadPath, bool IsFolder);

/// <summary>Live progress of a backup Run; counts so far.</summary>
/// <param name="Files">Files finished so far (read or reused unchanged from the Parent snapshot).</param>
/// <param name="Dirs">Folders finished so far.</param>
/// <param name="BytesRead">Bytes of file content read so far.</param>
/// <param name="BytesReused">Bytes of file content reused from the Parent snapshot without being read.</param>
/// <param name="CurrentPath">The file or folder being processed.</param>
public sealed record BackupProgress(long Files, long Dirs, long BytesRead, long BytesReused, string? CurrentPath)
{
    /// <summary>
    /// Bytes added to the Repository so far (packs and index files); the last progress of a run matches
    /// <see cref="BackupSummary.BytesAdded"/>.
    /// </summary>
    public long BytesAdded { get; init; }

    /// <summary>Files the sources hold, as the counting pass alongside the backup found them; 0 until <see cref="CountingFinished"/>.</summary>
    public long TotalFiles { get; init; }

    /// <summary>
    /// Bytes of file content and alternate data streams (of files and folders) the sources hold; 0 until <see cref="CountingFinished"/>. <see cref="BytesRead"/> plus
    /// <see cref="BytesReused"/> grows to it.
    /// </summary>
    public long TotalBytes { get; init; }

    /// <summary>Whether the counting pass finished, so the totals are known; it never does for a run whose count failed.</summary>
    public bool CountingFinished { get; init; }

    /// <summary>Whether the counting pass gave up, so the totals stay unknown for the rest of the run (it goes on).</summary>
    public bool CountingFailed { get; init; }
}

/// <summary>The numbers recorded in a Snapshot's summary.</summary>
/// <param name="Files">Files stored in the Snapshot.</param>
/// <param name="Dirs">Folders stored in the Snapshot, including the sources themselves.</param>
/// <param name="BytesRead">Bytes of file content read from the sources.</param>
/// <param name="BytesAdded">Bytes this run added to the Repository (packs and index files); unchanged or duplicate content adds nothing.</param>
/// <param name="Warnings">Number of warnings.</param>
/// <param name="Duration">Wall-clock duration of the run.</param>
public sealed record BackupSummary(long Files, long Dirs, long BytesRead, long BytesAdded, int Warnings, TimeSpan Duration);

/// <summary>The result of a backup Run.</summary>
/// <param name="Outcome">
/// Succeeded, or CompletedWithWarnings when some sources could not be read; Failed when writing to the Repository
/// failed (see <see cref="Error"/>); Cancelled when the run was cancelled before its snapshot was written.
/// </param>
/// <param name="SnapshotId">ID of the new Snapshot; <see langword="null"/> when the run Failed or was Cancelled (no snapshot is visible then).</param>
/// <param name="Summary">The numbers also recorded in the Snapshot; for a run without a snapshot, the work done until it ended.</param>
/// <param name="Warnings">Every warning of the run.</param>
public sealed record BackupResult(RunOutcome Outcome, string? SnapshotId, BackupSummary Summary, IReadOnlyList<RunWarning> Warnings)
{
    /// <summary>Why the run Failed; <see langword="null"/> for any other outcome.</summary>
    public string? Error { get; init; }
}

/// <summary>What to restore and where.</summary>
/// <param name="SnapshotId">A Snapshot ID, or a prefix of one that matches exactly one Snapshot.</param>
/// <param name="TargetPath">
/// The folder to restore into. Each top-level entry of the Snapshot (or each selected path) is restored inside it, at
/// its path within the Snapshot. Without <see cref="Conflicts"/> it must not exist yet or be empty.
/// </param>
public sealed record RestoreRequest(string SnapshotId, string TargetPath)
{
    /// <summary>
    /// Files or folders to restore, as paths within the Snapshot (for example <c>Documents/report.docx</c>; '/' or ''
    /// separated, matched case-insensitively). Empty restores the whole Snapshot.
    /// </summary>
    public IReadOnlyList<string> Paths { get; init; } = [];

    /// <summary>
    /// What to do when a file being restored already exists in the target. Null refuses a target folder that is not
    /// empty (<see cref="RepositoryError.TargetNotEmpty"/>); with a policy, existing folders are merged into.
    /// </summary>
    public ConflictPolicy? Conflicts { get; init; }

    /// <summary>
    /// Apply each restored file's and folder's stored security descriptor (owner, group and DACL). Off by default, so a
    /// restore onto another PC or account does not create entries the user cannot open (ADR 0014); the service allows it
    /// for administrators only. A descriptor that cannot be applied is a warning for that entry.
    /// </summary>
    public bool RestoreSecurityDescriptors { get; init; }
}

/// <summary>What a restore does when the target already has an entry where a file or folder is to be restored.</summary>
public enum ConflictPolicy
{
    /// <summary>Leave the existing entry alone and do not restore that file (or folder).</summary>
    Skip,

    /// <summary>
    /// Replace an existing file. The new content is fully written and verified before it replaces the old file. A folder
    /// is never replaced by a file, nor a file by a folder; such an entry is skipped with a warning.
    /// </summary>
    Overwrite,

    /// <summary>Restore next to the existing entry under a free name: <c>name (1).ext</c>, <c>name (2).ext</c>, ...</summary>
    KeepBoth,
}

/// <param name="Files">Files restored.</param>
/// <param name="Dirs">Folders created.</param>
/// <param name="BytesWritten">Bytes of file content written.</param>
/// <param name="Duration">Wall-clock duration of the restore.</param>
public sealed record RestoreSummary(long Files, long Dirs, long BytesWritten, TimeSpan Duration)
{
    /// <summary>
    /// Files not restored because of the conflict policy (or because a folder was in the way). Files kept both are not
    /// among them, nor files another program had open (each has a <see cref="WarningCodes.FileInUse"/> warning).
    /// </summary>
    public long FilesSkipped { get; init; }

    /// <summary>Files written alongside an existing file under a free name (<c>name (1).ext</c>); also counted in <see cref="RestoreSummary.Files"/>.</summary>
    public long FilesKeptBoth { get; init; }

    /// <summary>Files (and folders) not restored because their data in the Repository is damaged. Each has a warning.</summary>
    public long FilesFailed { get; init; }
}

/// <summary>Restore progress, reported as data is written.</summary>
/// <param name="FilesTotal">Files selected for restore.</param>
/// <param name="BytesTotal">Bytes of file content selected for restore.</param>
/// <param name="FilesDone">Files handled so far: restored, skipped or failed.</param>
/// <param name="BytesDone">Bytes handled so far, including those of skipped and failed files.</param>
/// <param name="CurrentPath">The path within the Snapshot being restored, if any.</param>
public sealed record RestoreProgress(long FilesTotal, long BytesTotal, long FilesDone, long BytesDone, string? CurrentPath);

/// <summary>The result of a restore.</summary>
/// <param name="Outcome">
/// Succeeded; CompletedWithWarnings; Failed when some data could not be restored because it is damaged (the rest is
/// restored); or Cancelled.
/// </param>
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

/// <summary>Verify progress, reported after each pack and each snapshot it checks.</summary>
/// <param name="Packs">Indexed packs to check.</param>
/// <param name="PacksChecked">Packs checked so far.</param>
/// <param name="SnapshotsChecked">Snapshots whose trees were checked so far (after all packs).</param>
public sealed record VerifyProgress(int Packs, int PacksChecked, int SnapshotsChecked)
{
    /// <summary>
    /// Bytes of the packs to read, as the index places their blobs: those whose data is read for a data verify (the
    /// sampled share), else every indexed pack.
    /// </summary>
    public long BytesTotal { get; init; }

    /// <summary>Bytes of those packs checked so far; reaches <see cref="BytesTotal"/> once every pack is checked.</summary>
    public long BytesDone { get; init; }

    /// <summary>Problems found so far.</summary>
    public int Problems { get; init; }

    /// <summary>Whether the verify also reads the data of packs (<see cref="VerifyRequest.ReadData"/>).</summary>
    public bool ReadsData { get; init; }

    /// <summary>Whether a data verify reads a sample of the packs only (<see cref="VerifyRequest.ReadDataSubset"/> below 1).</summary>
    public bool ReadsSample { get; init; }
}

/// <summary>The result of Verify. Verify never writes to the Repository.</summary>
/// <param name="Outcome">
/// Succeeded when the Repository is intact; Failed when Verify found problems, or could not read the Repository (see
/// <see cref="Error"/>); Cancelled.
/// </param>
/// <param name="Problems">Every problem found (so far, if the run did not finish); empty for an intact Repository.</param>
/// <param name="Summary">What was checked.</param>
/// <param name="Warnings">Every warning of the run.</param>
public sealed record VerifyResult(RunOutcome Outcome, IReadOnlyList<VerifyProblem> Problems, VerifySummary Summary, IReadOnlyList<RunWarning> Warnings)
{
    /// <summary>Why Verify could not finish reading the Repository; <see langword="null"/> otherwise.</summary>
    public string? Error { get; init; }

    /// <summary>Whether Verify ran to the end and found no problem.</summary>
    public bool IsIntact => Outcome is RunOutcome.Succeeded or RunOutcome.CompletedWithWarnings && Problems.Count == 0;
}
