using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

using ShadowBackup.Format;

namespace ShadowBackup.Chunking;

/// <summary>
/// FastCDC content-defined chunking with normalized chunking (docs/format.md §7).
/// The gear table is derived from the repository's gear seed, so chunk boundaries do not leak content fingerprints.
/// </summary>
internal sealed class Chunker
{
    private readonly ulong[] _gear;
    private readonly int _min;
    private readonly int _avg;
    private readonly int _max;
    private readonly ulong _maskSmall;
    private readonly ulong _maskLarge;

    public Chunker(ReadOnlySpan<byte> gearSeed, ChunkerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.Alg != "fastcdc" || config.Min < 64 || config.Avg <= config.Min || config.Max <= config.Avg || !BitOperations.IsPow2(config.Avg))
        {
            throw new RepositoryException(RepositoryError.Corrupt, "The repository config has unsupported chunker parameters.");
        }

        _gear = GearTable(gearSeed);
        _min = config.Min;
        _avg = config.Avg;
        _max = config.Max;
        var bits = BitOperations.Log2((uint)config.Avg);
        _maskSmall = TopBits(bits + 2);
        _maskLarge = TopBits(bits - 2);
    }

    /// <summary>The largest chunk this chunker produces.</summary>
    public int MaxSize => _max;

    /// <summary>
    /// The 256-entry gear table: HMAC-SHA256(gearSeed, uint32 LE counter) for counters 0..63, each 32-byte output
    /// read as four little-endian <see langword="ulong"/> values, in order.
    /// </summary>
    public static ulong[] GearTable(ReadOnlySpan<byte> gearSeed)
    {
        var table = new ulong[256];
        Span<byte> counter = stackalloc byte[4];
        Span<byte> block = stackalloc byte[32];
        for (var i = 0; i < 64; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(counter, (uint)i);
            HMACSHA256.HashData(gearSeed, counter, block);
            for (var j = 0; j < 4; j++)
            {
                table[(i * 4) + j] = BinaryPrimitives.ReadUInt64LittleEndian(block[(j * 8)..]);
            }
        }

        return table;
    }

    /// <summary>Returns the length of the next chunk at the start of <paramref name="data"/>.</summary>
    /// <param name="data">Buffered input; holds at least <see cref="MaxSize"/> bytes unless the stream ends sooner.</param>
    public int NextCut(ReadOnlySpan<byte> data)
    {
        var n = data.Length;
        if (n <= _min)
        {
            return n;
        }

        var end = Math.Min(n, _max);
        var normal = Math.Min(end, _avg);
        ulong hash = 0;
        var i = _min;
        for (; i < normal; i++)
        {
            hash = (hash << 1) + _gear[data[i]];
            if ((hash & _maskSmall) == 0)
            {
                return i + 1;
            }
        }

        for (; i < end; i++)
        {
            hash = (hash << 1) + _gear[data[i]];
            if ((hash & _maskLarge) == 0)
            {
                return i + 1;
            }
        }

        return end;
    }

    /// <summary>Splits a stream into chunks. Each yielded buffer is valid only until the next iteration.</summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ChunkAsync(Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var buffer = ArrayPool<byte>.Shared.Rent(_max);
        try
        {
            var length = 0;
            var eof = false;
            while (true)
            {
                while (!eof && length < _max)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(length, _max - length), cancellationToken).ConfigureAwait(false);
                    eof = read == 0;
                    length += read;
                }

                if (length == 0)
                {
                    yield break;
                }

                var cut = NextCut(buffer.AsSpan(0, length));
                yield return buffer.AsMemory(0, cut);
                Buffer.BlockCopy(buffer, cut, buffer, 0, length - cut);
                length -= cut;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static ulong TopBits(int count) => count <= 0 ? 0 : ulong.MaxValue << (64 - count);
}
