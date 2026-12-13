namespace ShadowBackup.Runs;

/// <summary>
/// Degree of parallelism and memory limits of the backup pipeline (scan → read → chunk → hash → compress+encrypt →
/// pack → write). Memory in flight is bounded by these numbers and the repository's chunk and pack sizes, never by
/// the size of a file or of the repository:
/// <c>BufferBudget</c> (chunks between read and pack) + <c>Readers</c> × max chunk (read buffers)
/// + 2 × pack target (one open pack per blob type) + (<c>Uploaders</c> + 2) × pack target (finished packs).
/// </summary>
/// <param name="Readers">Files read and chunked at the same time.</param>
/// <param name="Hashers">Workers computing Blob IDs and deduplicating.</param>
/// <param name="Sealers">Workers compressing and encrypting blobs, each with its own compressor.</param>
/// <param name="Uploaders">Packs written to the backend at the same time.</param>
/// <param name="BufferBudget">Bytes of chunk data allowed between being read and being added to a pack.</param>
/// <param name="PendingFolders">Scanned folders waiting for their tree to be stored before the scan pauses.</param>
internal sealed record BackupPipelineOptions(int Readers, int Hashers, int Sealers, int Uploaders, long BufferBudget, int PendingFolders)
{
    public static BackupPipelineOptions Default { get; } = new(
        Readers: Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
        Hashers: Math.Max(1, Environment.ProcessorCount / 2),
        Sealers: Environment.ProcessorCount,
        Uploaders: 2,
        BufferBudget: 64L * 1024 * 1024,
        PendingFolders: 1024);

    /// <summary>
    /// Packs uploaded before an index file for them is written, so an interrupted run loses at most this many packs
    /// (plus those still uploading) and the next run reuses the rest (resume, docs/format.md §13.1). Must be at least 1.
    /// </summary>
    public int IndexEveryPacks
    {
        get => _indexEveryPacks;
        init => _indexEveryPacks = value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "At least one pack per index file.");
    }

    private readonly int _indexEveryPacks = DefaultIndexEveryPacks;

    /// <summary>Called with each entry the counting pass comes to (tests make the count fail with it); <see langword="null"/> for none.</summary>
    public Action<string>? OnCounting { get; init; }

    public const int DefaultIndexEveryPacks = 8;
}
