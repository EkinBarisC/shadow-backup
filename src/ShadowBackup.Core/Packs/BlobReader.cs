using System.Security.Cryptography;

using ShadowBackup.Compression;
using ShadowBackup.Crypto;
using ShadowBackup.Format;
using ShadowBackup.Storage;

namespace ShadowBackup.Packs;

/// <summary>Reads blobs by ID with a range-get on their pack, and verifies every one: authentication, type and Blob ID.</summary>
internal sealed class BlobReader(IStorageBackend backend, RepositoryKeys keys, ICompressor compressor, RepositoryIndex index)
{
    /// <exception cref="RepositoryException">
    /// <see cref="RepositoryError.Corrupt"/> if the blob is not indexed, is missing, fails authentication or does not match its ID.
    /// </exception>
    public async Task<byte[]> ReadAsync(BlobId id, BlobType type, CancellationToken cancellationToken)
    {
        if (!index.TryGet(id, out var location) || location.Blob.Type != type)
        {
            throw Corrupt(id, "is not in the index");
        }

        var blob = location.Blob;
        byte[] envelope;
        try
        {
            envelope = await backend.GetRangeAsync(RepositoryLayout.PackName(location.PackId), blob.Offset, blob.Length, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StorageObjectNotFoundException or ArgumentOutOfRangeException)
        {
            throw Corrupt(id, $"is missing from pack {location.PackId}", ex);
        }

        if (!Envelope.TryOpen(keys.EncKey, BlobWriter.ObjectTypeOf(type), envelope, out var stored))
        {
            throw Corrupt(id, "failed authentication");
        }

        byte[] plaintext;
        try
        {
            plaintext = blob.Compressed ? compressor.Decompress(stored, blob.RawLength) : stored;
        }
        catch (InvalidDataException ex)
        {
            throw Corrupt(id, "does not decompress", ex);
        }

        var actual = BlobId.Compute(keys.MacKey, plaintext);
        return actual == id && plaintext.Length == blob.RawLength ? plaintext : throw Corrupt(id, "does not match its Blob ID");
    }

    private static RepositoryException Corrupt(BlobId id, string problem, Exception? inner = null) =>
        new(RepositoryError.Corrupt, $"Blob {id} {problem}.", inner);
}
