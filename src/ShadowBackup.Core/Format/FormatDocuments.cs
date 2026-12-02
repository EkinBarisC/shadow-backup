using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShadowBackup.Format;

/// <summary>Plaintext repository marker, <c>shadow-backup.repo</c> (docs/format.md §3).</summary>
internal sealed record RepositoryMarker(string Magic, int FormatVersion, Guid RepositoryId)
{
    public const string ExpectedMagic = "shadow-backup";
}

/// <summary>Plaintext key file, <c>keys/&lt;id&gt;</c> (docs/format.md §4.2).</summary>
internal sealed record KeyFileDocument(string Kind, DateTimeOffset Created, KdfDocument Kdf, byte[] Wrapped);

internal sealed record KdfDocument(
    string Alg,
    [property: JsonPropertyName("m")] int MemoryKiB,
    [property: JsonPropertyName("t")] int Iterations,
    [property: JsonPropertyName("p")] int Parallelism,
    byte[] Salt);

/// <summary>Encrypted repository config, <c>config</c> (docs/format.md §6).</summary>
internal sealed record RepositoryConfig(int FormatVersion, ChunkerConfig Chunker, int PackTargetSize, CompressionConfig Compression)
{
    public static RepositoryConfig Default { get; } = new(
        FormatVersion: RepositoryLayout.FormatVersion,
        Chunker: new ChunkerConfig("fastcdc", Min: 256 * 1024, Avg: 1024 * 1024, Max: 8 * 1024 * 1024),
        PackTargetSize: 32 * 1024 * 1024,
        Compression: new CompressionConfig("zstd", Level: 3));
}

internal sealed record ChunkerConfig(string Alg, int Min, int Avg, int Max);

internal sealed record CompressionConfig(string Alg, int Level);

/// <summary>Encrypted, zstd-compressed index file, <c>index/&lt;id&gt;</c> (docs/format.md §9).</summary>
internal sealed record IndexDocument(IReadOnlyList<string> Supersedes, IReadOnlyList<IndexPack> Packs);

internal sealed record IndexPack(string Id, IReadOnlyList<IndexBlob> Blobs);

/// <param name="Id">Blob ID.</param>
/// <param name="Type">Data or tree.</param>
/// <param name="Offset">Byte offset of the blob envelope in the pack.</param>
/// <param name="Length">Stored length of the blob envelope inside the pack.</param>
/// <param name="Compressed">Whether the plaintext was zstd-compressed before encryption.</param>
/// <param name="RawLength">Length of the uncompressed plaintext.</param>
internal sealed record IndexBlob(BlobId Id, BlobType Type, long Offset, int Length, bool Compressed, int RawLength);

/// <summary>Encrypted snapshot, <c>snapshots/&lt;id&gt;</c> (docs/format.md §11).</summary>
internal sealed record SnapshotDocument(
    DateTimeOffset Time,
    BlobId Tree,
    string? Parent,
    string Host,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> Tags,
    string Outcome,
    SnapshotSummary Summary,
    string Program)
{
    /// <summary>Absent for a manual backup. Optional on read: older snapshots have no <c>plan</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SnapshotPlanDocument? Plan { get; init; }
}

/// <summary>The Plan a snapshot was taken for (docs/format.md §11).</summary>
internal sealed record SnapshotPlanDocument(Guid Id, string Name);

internal sealed record SnapshotSummary(long Files, long Dirs, long BytesRead, long BytesAdded, long Warnings, long DurationMs);

/// <summary>
/// A tree blob (docs/format.md §10). Serialized deterministically: nodes sorted by name (ordinal),
/// properties in declaration order, absent properties omitted, no whitespace.
/// </summary>
internal sealed record TreeDocument(IReadOnlyList<TreeNode> Nodes);

internal sealed record TreeNode(string Name, NodeType Type)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Size { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Btime { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Mtime { get; init; }

    /// <summary>NTFS change time (metadata or content changed); used for change detection.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Ctime { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Attributes { get; init; }

    /// <summary>File ID (<c>0x</c> + 16 hex digits); used only for change detection, never restored.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FileId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BlobId>? Content { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BlobId? Subtree { get; init; }

    /// <summary>A symlink's or junction's target, exactly as stored in the link.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LinkTarget { get; init; }

    /// <summary><see langword="true"/> for a symlink whose target is relative to the link's folder; omitted otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Relative { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<NodeType>))]
internal enum NodeType
{
    [JsonStringEnumMemberName("file")]
    File,

    [JsonStringEnumMemberName("dir")]
    Dir,

    [JsonStringEnumMemberName("symlink")]
    Symlink,

    [JsonStringEnumMemberName("junction")]
    Junction,
}

/// <summary>Encrypted lock, <c>locks/&lt;id&gt;</c> (docs/format.md §12).</summary>
/// <param name="Exclusive">Exclusive (prune) or shared (backup, restore, forget).</param>
/// <param name="Host">Machine name of the holder.</param>
/// <param name="Pid">Process ID of the holder.</param>
/// <param name="Operation">What the holder is doing, e.g. <c>backup</c>.</param>
/// <param name="Time">When the lock was first taken.</param>
/// <param name="Refreshed">When the holder last refreshed it; staleness is judged from this.</param>
internal sealed record LockDocument(bool Exclusive, string Host, int Pid, string Operation, DateTimeOffset Time, DateTimeOffset Refreshed);

/// <summary>Source-generated JSON for every format document: camelCase, compact, no comments or trailing commas.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(RepositoryMarker))]
[JsonSerializable(typeof(KeyFileDocument))]
[JsonSerializable(typeof(RepositoryConfig))]
[JsonSerializable(typeof(IndexDocument))]
[JsonSerializable(typeof(SnapshotDocument))]
[JsonSerializable(typeof(TreeDocument))]
[JsonSerializable(typeof(LockDocument))]
internal sealed partial class FormatJson : JsonSerializerContext
{
    /// <summary>Parses a format document, mapping any malformed input to <see cref="JsonException"/>.</summary>
    public static T Parse<T>(ReadOnlySpan<byte> utf8, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Deserialize(utf8, typeInfo) ?? throw new JsonException("Document is null.");
}
