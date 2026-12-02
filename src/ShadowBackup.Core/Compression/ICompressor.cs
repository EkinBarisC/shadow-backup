using ZstdSharp;

namespace ShadowBackup.Compression;

/// <summary>Compresses blob plaintext (ADR 0006). Instances are not thread-safe.</summary>
internal interface ICompressor : IDisposable
{
    /// <summary>Returns the compressed form, or <see langword="null"/> if compressing does not make the data smaller.</summary>
    byte[]? TryCompress(ReadOnlySpan<byte> raw);

    /// <summary>Always compresses; the frame records its own content size.</summary>
    byte[] Compress(ReadOnlySpan<byte> raw);

    /// <summary>Decompresses a frame produced by <see cref="Compress"/>.</summary>
    /// <exception cref="InvalidDataException">The data is not a valid frame or exceeds <paramref name="maxLength"/>.</exception>
    byte[] DecompressFrame(ReadOnlySpan<byte> compressed, long maxLength);

    /// <summary>Decompresses data that is exactly <paramref name="rawLength"/> bytes uncompressed.</summary>
    /// <exception cref="InvalidDataException">The data is not a valid frame of that length.</exception>
    byte[] Decompress(ReadOnlySpan<byte> compressed, int rawLength);
}

/// <summary>zstd through ZstdSharp.Port; the standard frame format keeps data readable by any zstd implementation.</summary>
internal sealed class ZstdCompressor(int level) : ICompressor
{
    private readonly Compressor _compressor = new(level);
    private readonly Decompressor _decompressor = new();

    public byte[]? TryCompress(ReadOnlySpan<byte> raw)
    {
        var compressed = _compressor.Wrap(raw);
        return compressed.Length < raw.Length ? compressed.ToArray() : null;
    }

    public byte[] Compress(ReadOnlySpan<byte> raw) => _compressor.Wrap(raw).ToArray();

    public byte[] Decompress(ReadOnlySpan<byte> compressed, int rawLength)
    {
        // One spare byte detects a frame that is longer than claimed.
        var buffer = new byte[rawLength + 1];
        int written;
        try
        {
            written = _decompressor.Unwrap(compressed, buffer);
        }
        catch (ZstdException ex)
        {
            throw new InvalidDataException("Invalid zstd frame.", ex);
        }

        return written == rawLength ? buffer[..rawLength] : throw new InvalidDataException("The zstd frame has an unexpected length.");
    }

    public byte[] DecompressFrame(ReadOnlySpan<byte> compressed, long maxLength)
    {
        var size = Decompressor.GetDecompressedSize(compressed);
        if (size > (ulong)Math.Min(maxLength, Array.MaxLength))
        {
            throw new InvalidDataException("The zstd frame is larger than allowed.");
        }

        return Decompress(compressed, (int)size);
    }

    public void Dispose()
    {
        _compressor.Dispose();
        _decompressor.Dispose();
    }
}
