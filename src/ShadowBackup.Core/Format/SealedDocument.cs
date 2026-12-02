using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using ShadowBackup.Compression;
using ShadowBackup.Crypto;

namespace ShadowBackup.Format;

/// <summary>
/// Encrypted JSON documents (config, snapshots, indexes): <c>Envelope(type, [zstd](json))</c>.
/// Index files are zstd-compressed before encryption; config and snapshots are not (docs/format.md §6, §9, §11).
/// </summary>
internal static class SealedDocument
{
    /// <summary>Largest decompressed document a reader accepts, so a hostile frame cannot exhaust memory.</summary>
    private const long MaxDocumentLength = 1L << 30;

    public static byte[] Seal<T>(ReadOnlySpan<byte> encKey, ObjectType type, T document, JsonTypeInfo<T> typeInfo, ICompressor? compressor = null)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(document, typeInfo);
        return Envelope.Seal(encKey, type, compressor is null ? json : compressor.Compress(json));
    }

    /// <exception cref="RepositoryException"><see cref="RepositoryError.Corrupt"/> if the document fails authentication or is malformed.</exception>
    public static T Open<T>(string name, ReadOnlySpan<byte> encKey, ObjectType type, ReadOnlySpan<byte> stored, JsonTypeInfo<T> typeInfo, ICompressor? compressor = null)
    {
        if (!Envelope.TryOpen(encKey, type, stored, out var plaintext))
        {
            throw new RepositoryException(RepositoryError.Corrupt, $"'{name}' failed authentication.");
        }

        try
        {
            var json = compressor is null ? plaintext : compressor.DecompressFrame(plaintext, MaxDocumentLength);
            return FormatJson.Parse(json, typeInfo);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            throw new RepositoryException(RepositoryError.Corrupt, $"'{name}' is malformed.", ex);
        }
    }
}
