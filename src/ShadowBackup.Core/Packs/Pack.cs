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

    public void Add(BlobId id, ReadOnlySpan<byte> envelope, bool compressed, int rawLength) =>
        AddOwned(id, envelope.ToArray(), compressed, rawLength);

    /// <summary>Like <see cref="Add"/>, but keeps <paramref name="envelope"/> without copying it; the caller must not change it.</summary>
    public void AddOwned(BlobId id, byte[] envelope, bool compressed, int rawLength)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        _blobs.Add(new IndexBlob(id, Type, Length, envelope.Length, compressed, rawLength));
        _envelopes.Add(envelope);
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

/// <summary>Reads the encrypted header of a complete pack (docs/format.md §8).</summary>
internal static class PackReader
{
    /// <summary>Returns the header entries, or <see langword="null"/> if the header is truncated, fails authentication or is malformed.</summary>
    public static IReadOnlyList<IndexBlob>? TryReadHeader(ReadOnlySpan<byte> encKey, ReadOnlySpan<byte> pack)
    {
        if (pack.Length < 4)
        {
            return null;
        }

        var headerLength = BinaryPrimitives.ReadUInt32LittleEndian(pack[^4..]);
        if (headerLength > (uint)(pack.Length - 4)
            || !Envelope.TryOpen(encKey, ObjectType.PackHeader, pack.Slice(pack.Length - 4 - (int)headerLength, (int)headerLength), out var header)
            || header.Length % PackBuilder.HeaderEntrySize != 0)
        {
            return null;
        }

        var entries = new List<IndexBlob>(header.Length / PackBuilder.HeaderEntrySize);
        for (var offset = 0; offset < header.Length; offset += PackBuilder.HeaderEntrySize)
        {
            var entry = header.AsSpan(offset, PackBuilder.HeaderEntrySize);
            if (entry[0] > 1 || entry[1] > 1)
            {
                return null;
            }

            entries.Add(new IndexBlob(
                BlobId.FromBytes(entry.Slice(2, BlobId.Size)),
                (BlobType)entry[0],
                (long)BinaryPrimitives.ReadUInt64LittleEndian(entry[34..]),
                (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[42..]),
                entry[1] == 1,
                (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[46..])));
        }

        return entries;
    }
}
