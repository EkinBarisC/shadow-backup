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

/// <summary>Source-generated JSON for every format document: camelCase, compact, no comments or trailing commas.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(RepositoryMarker))]
[JsonSerializable(typeof(KeyFileDocument))]
[JsonSerializable(typeof(RepositoryConfig))]
internal sealed partial class FormatJson : JsonSerializerContext
{
    /// <summary>Parses a format document, mapping any malformed input to <see cref="JsonException"/>.</summary>
    public static T Parse<T>(ReadOnlySpan<byte> utf8, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Deserialize(utf8, typeInfo) ?? throw new JsonException("Document is null.");
}
