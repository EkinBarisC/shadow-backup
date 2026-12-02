using System.Buffers.Binary;

using ShadowBackup.Crypto;
using ShadowBackup.Format;

namespace ShadowBackup.Packs;

/// <summary>
/// Builds one pack in memory (docs/format.md §8):
/// <c>blob envelopes | header envelope | header_length (uint32 LE)</c>.
/// </summary>
internal sealed class PackBuilder(BlobType type)
{
    /// <summary>type u8 | compressed u8 | blobId 32 | offset u64 LE | storedLength u32 LE | rawLength u32 LE.</summary>
    public const int HeaderEntrySize = 1 + 1 + BlobId.Size + 8 + 4 + 4;

    private readonly List<byte[]> _envelopes = [];
    private readonly List<IndexBlob> _blobs = [];

    public BlobType Type { get; } = type;

    public long Length { get; private set; }

    public int Count => _blobs.Count;

    public IReadOnlyList<IndexBlob> Blobs => _blobs;

    public void Add(BlobId id, ReadOnlySpan<byte> envelope, bool compressed, int rawLength)
    {
        _blobs.Add(new IndexBlob(id, Type, Length, envelope.Length, compressed, rawLength));
        _envelopes.Add(envelope.ToArray());
        Length += envelope.Length;
    }

    /// <summary>Appends the encrypted header and returns the complete pack.</summary>
    public byte[] Finish(ReadOnlySpan<byte> encKey)
    {
        var header = new byte[_blobs.Count * HeaderEntrySize];
        for (var i = 0; i < _blobs.Count; i++)
        {
            var blob = _blobs[i];
            var entry = header.AsSpan(i * HeaderEntrySize, HeaderEntrySize);
            entry[0] = (byte)blob.Type;
            entry[1] = blob.Compressed ? (byte)1 : (byte)0;
            blob.Id.WriteBytes(entry.Slice(2, BlobId.Size));
            BinaryPrimitives.WriteUInt64LittleEndian(entry[34..], (ulong)blob.Offset);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[42..], (uint)blob.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[46..], (uint)blob.RawLength);
        }

        var sealedHeader = Envelope.Seal(encKey, ObjectType.PackHeader, header);
        var pack = new byte[Length + sealedHeader.Length + 4];
        var position = 0;
        foreach (var envelope in _envelopes)
        {
            envelope.CopyTo(pack, position);
            position += envelope.Length;
        }

        sealedHeader.CopyTo(pack, position);
        BinaryPrimitives.WriteUInt32LittleEndian(pack.AsSpan(position + sealedHeader.Length), (uint)sealedHeader.Length);
        return pack;
    }
}
