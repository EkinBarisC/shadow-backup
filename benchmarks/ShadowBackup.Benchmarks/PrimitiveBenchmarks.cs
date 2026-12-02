using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;

using ShadowBackup.Chunking;
using ShadowBackup.Compression;
using ShadowBackup.Crypto;
using ShadowBackup.Format;

namespace ShadowBackup.Benchmarks;

/// <summary>
/// Single-threaded throughput of the per-chunk steps of a backup, each over 16 MiB of half-compressible data
/// (random 4 KiB blocks alternating with zero blocks), processed in 1 MiB pieces (the default average chunk size).
/// </summary>
[Config(typeof(Config))]
[MemoryDiagnoser]
[ProcessedBytes(DataSize)]
public class PrimitiveBenchmarks
{
    public const int DataSize = 16 * 1024 * 1024;
    private const int Piece = 1024 * 1024;

    private byte[] _data = [];
    private RepositoryKeys _keys = null!;
    private Chunker _chunker = null!;
    private ZstdCompressor _compressor = null!;

    [GlobalSetup]
    public void Setup()
    {
        _data = new byte[DataSize];
        var random = new Random(42);
        for (var offset = 0; offset < DataSize; offset += 8 * 1024)
        {
            random.NextBytes(_data.AsSpan(offset, 4 * 1024));
        }

        _keys = RepositoryKeys.Derive(RepositoryKeys.NewMasterSecret(), Guid.NewGuid());
        _chunker = new Chunker(_keys.GearSeed, RepositoryConfig.Default.Chunker);
        _compressor = new ZstdCompressor(RepositoryConfig.Default.Compression.Level);
    }

    [GlobalCleanup]
    public void Cleanup() => _compressor.Dispose();

    /// <summary>FastCDC boundaries with the default parameters (256 KiB / 1 MiB / 8 MiB).</summary>
    [Benchmark]
    public int Chunk()
    {
        var chunks = 0;
        for (var offset = 0; offset < DataSize; chunks++)
        {
            offset += _chunker.NextCut(_data.AsSpan(offset));
        }

        return chunks;
    }

    /// <summary>Blob IDs: HMAC-SHA256 with the repository's MAC key.</summary>
    [Benchmark]
    public int Hash()
    {
        var combined = 0;
        for (var offset = 0; offset < DataSize; offset += Piece)
        {
            combined ^= BlobId.Compute(_keys.MacKey, _data.AsSpan(offset, Piece)).GetHashCode();
        }

        return combined;
    }

    /// <summary>zstd at the default level 3.</summary>
    [Benchmark]
    public long Compress()
    {
        long total = 0;
        for (var offset = 0; offset < DataSize; offset += Piece)
        {
            total += _compressor.TryCompress(_data.AsSpan(offset, Piece))?.Length ?? Piece;
        }

        return total;
    }

    /// <summary>The blob envelope: AES-256-GCM with a random nonce.</summary>
    [Benchmark]
    public long Encrypt()
    {
        long total = 0;
        for (var offset = 0; offset < DataSize; offset += Piece)
        {
            total += Envelope.Seal(_keys.EncKey, ObjectType.DataBlob, _data.AsSpan(offset, Piece)).Length;
        }

        return total;
    }

    private sealed class Config : ManualConfig
    {
        public Config()
        {
            AddJob(Job.Default.WithWarmupCount(3).WithIterationCount(10).WithLaunchCount(1));
            AddColumn(new ThroughputColumn());
        }
    }
}
