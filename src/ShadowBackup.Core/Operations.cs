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

    /// <summary>
    /// Patterns of paths never to back up, matched case-insensitively against full paths, for example <c>**\node_modules</c>.
    /// <c>*</c> matches within a path segment, <c>?</c> one character and <c>**</c> any number of segments; a pattern
    /// without a drive or leading separator matches at any depth. An excluded folder is skipped with all its contents.
    /// </summary>
    public IReadOnlyList<string> Excludes { get; init; } = [];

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
    /// <summary>Files not restored because of the conflict policy (or because a folder was in the way).</summary>
    public long FilesSkipped { get; init; }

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
