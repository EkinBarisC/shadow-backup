namespace ShadowBackup;

/// <summary>The Plan a Snapshot was taken for.</summary>
/// <param name="Id">The plan's ID; stable across renames.</param>
/// <param name="Name">The plan's name when the snapshot was taken.</param>
public sealed record SnapshotPlan(Guid Id, string Name);

/// <summary>A Snapshot as listed: its ID and the metadata stored with it.</summary>
/// <param name="Id">The full snapshot ID (64 hex characters).</param>
/// <param name="Time">When the backup run started.</param>
/// <param name="Parent">The Parent snapshot's ID, if any.</param>
/// <param name="Host">The machine that took the snapshot.</param>
/// <param name="Plan">The Plan it was taken for; <see langword="null"/> for a manual backup.</param>
/// <param name="Paths">The full paths of the backup sources.</param>
/// <param name="Tags">Labels stored with the snapshot.</param>
/// <param name="Outcome">Succeeded or CompletedWithWarnings.</param>
/// <param name="Summary">The numbers of the run that took it, including bytes added.</param>
public sealed record SnapshotInfo(
    string Id,
    DateTimeOffset Time,
    string? Parent,
    string Host,
    SnapshotPlan? Plan,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> Tags,
    RunOutcome Outcome,
    BackupSummary Summary)
{
    /// <summary>The SID of the account that owns the snapshot; <see langword="null"/> for an unowned one (made offline or before M2).</summary>
    public string? OwnerSid { get; init; }

    /// <summary>Whether every source was read from a shadow copy (a consistent snapshot) rather than from the live files.</summary>
    public bool ShadowCopy { get; init; }

    /// <summary>The Blob ID of the snapshot's root tree (64 hex characters); read it with <see cref="TreeReader"/>.</summary>
    public string Tree { get; init; } = "";
}

/// <summary>
/// Narrows a snapshot listing. Every criterion given must match; an empty filter matches every snapshot.
/// </summary>
public sealed record SnapshotFilter
{
    /// <summary>Source paths the snapshot must all contain (compared as full paths, case-insensitively).</summary>
    public IReadOnlyList<string> Paths { get; init; } = [];

    /// <summary>Tags the snapshot must all carry (case-sensitive).</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>A plan name (case-insensitive) or plan ID the snapshot must belong to.</summary>
    public string? Plan { get; init; }

    /// <summary>
    /// The SID the snapshot must record as its owner (case-insensitive). Snapshots without an owner (made before M2 or
    /// offline) never match it.
    /// </summary>
    public string? OwnerSid { get; init; }
}

/// <summary>What part of a Snapshot's tree to list.</summary>
/// <param name="SnapshotId">A Snapshot ID, or a prefix of one that matches exactly one Snapshot.</param>
public sealed record TreeListRequest(string SnapshotId)
{
    /// <summary>
    /// A folder inside the snapshot whose contents to list, as segments separated by <c>\</c> or <c>/</c>
    /// starting at a top-level entry (for example <c>Documents\reports</c>). <see langword="null"/> or empty lists the top level.
    /// </summary>
    public string? Path { get; init; }

    /// <summary>List every descendant instead of only the direct children.</summary>
    public bool Recursive { get; init; }
}

/// <summary>The kind of a <see cref="TreeEntry"/>.</summary>
public enum TreeEntryType
{
    File,
    Dir,

    /// <summary>A symbolic link, stored as a link and never followed.</summary>
    Symlink,

    /// <summary>A junction (folder mount point), stored as a link and never followed.</summary>
    Junction,
}

/// <summary>One file, folder or link in a Snapshot's tree.</summary>
/// <param name="Path">The path inside the snapshot, segments separated by <c>\</c>, starting at a top-level entry.</param>
/// <param name="Type">File, folder, symlink or junction.</param>
/// <param name="Size">File size in bytes; <see langword="null"/> for folders and links.</param>
/// <param name="Mtime">Last-write time, if stored.</param>
public sealed record TreeEntry(string Path, TreeEntryType Type, long? Size, DateTimeOffset? Mtime)
{
    /// <summary>A link's target exactly as stored in the link; <see langword="null"/> for files and folders.</summary>
    public string? LinkTarget { get; init; }
}

/// <summary>The entries of a Snapshot's tree, in depth-first order with names sorted ordinally.</summary>
/// <param name="SnapshotId">The full ID of the listed Snapshot.</param>
/// <param name="Entries">The listed entries.</param>
public sealed record TreeListing(string SnapshotId, IReadOnlyList<TreeEntry> Entries);
