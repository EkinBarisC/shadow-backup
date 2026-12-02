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
