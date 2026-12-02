using System.Security.Cryptography;

namespace ShadowBackup.Crypto;

/// <summary>
/// The AES-256-GCM envelope <c>nonce (12) | ciphertext | tag (16)</c> (docs/format.md §5).
/// </summary>
internal static class Envelope
{
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int Overhead = NonceSize + TagSize;

    public static byte[] Seal(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        var envelope = new byte[Overhead + plaintext.Length];
        var nonce = envelope.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(
            nonce,
            plaintext,
            envelope.AsSpan(NonceSize, plaintext.Length),
            envelope.AsSpan(NonceSize + plaintext.Length, TagSize),
            associatedData);
        return envelope;
    }

    /// <summary>Decrypts and authenticates; returns <see langword="false"/> if the envelope is malformed or forged.</summary>
    public static bool TryOpen(ReadOnlySpan<byte> key, ReadOnlySpan<byte> envelope, ReadOnlySpan<byte> associatedData, out byte[] plaintext)
    {
        plaintext = [];
        if (envelope.Length < Overhead)
        {
            return false;
        }

        var result = new byte[envelope.Length - Overhead];
        using var aes = new AesGcm(key, TagSize);
        try
        {
            aes.Decrypt(
                envelope[..NonceSize],
                envelope.Slice(NonceSize, result.Length),
                envelope[^TagSize..],
                result,
                associatedData);
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }

        plaintext = result;
        return true;
    }

    public static byte[] Seal(ReadOnlySpan<byte> key, ObjectType type, ReadOnlySpan<byte> plaintext) =>
        Seal(key, plaintext, [(byte)type]);

    public static bool TryOpen(ReadOnlySpan<byte> key, ObjectType type, ReadOnlySpan<byte> envelope, out byte[] plaintext) =>
        TryOpen(key, envelope, [(byte)type], out plaintext);
}

/// <summary>The object type byte used as associated data (docs/format.md §5).</summary>
internal enum ObjectType : byte
{
    Config = 0x01,
    Snapshot = 0x02,
    Index = 0x03,
    Lock = 0x04,
    DataBlob = 0x10,
    TreeBlob = 0x11,
    PackHeader = 0x20,
}
