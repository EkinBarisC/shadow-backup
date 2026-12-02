using System.Security.Cryptography;
using System.Text.Json;

using ShadowBackup.Crypto;

namespace ShadowBackup.Format;

/// <summary>Wraps and unwraps the master secret in key files (docs/format.md §4.2).</summary>
internal static class KeyFile
{
    public const string Argon2idAlg = "argon2id";

    public static byte[] Create(Credential credential, ReadOnlySpan<byte> masterSecret, KdfParameters kdf, DateTimeOffset created)
    {
        var salt = RandomNumberGenerator.GetBytes(Argon2id.SaltSize);
        var kek = Argon2id.DeriveKek(credential.Secret, salt, kdf);
        try
        {
            var document = new KeyFileDocument(
                credential.Kind.ToFormatString(),
                created,
                new KdfDocument(Argon2idAlg, kdf.MemoryKiB, kdf.Iterations, kdf.Parallelism, salt),
                Envelope.Seal(kek, masterSecret, associatedData: []));
            return JsonSerializer.SerializeToUtf8Bytes(document, FormatJson.Default.KeyFileDocument);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <summary>Parses a key file; throws <see cref="RepositoryException"/> (<see cref="RepositoryError.Corrupt"/>) if it is malformed.</summary>
    public static KeyFileDocument Parse(string name, ReadOnlySpan<byte> stored)
    {
        KeyFileDocument document;
        try
        {
            document = FormatJson.Parse(stored, FormatJson.Default.KeyFileDocument);
        }
        catch (JsonException ex)
        {
            throw new RepositoryException(RepositoryError.Corrupt, $"Key file '{name}' is not valid JSON.", ex);
        }

        if (document.Kdf.Alg != Argon2idAlg || !ToParameters(document.Kdf).IsUsable || document.Kdf.Salt.Length != Argon2id.SaltSize)
        {
            throw new RepositoryException(RepositoryError.Corrupt, $"Key file '{name}' has unsupported key-derivation parameters.");
        }

        return document;
    }

    /// <summary>Returns the master secret, or <see langword="null"/> if <paramref name="credential"/> does not open this key file.</summary>
    public static byte[]? TryUnwrap(KeyFileDocument document, Credential credential)
    {
        if (document.Kind != credential.Kind.ToFormatString())
        {
            return null;
        }

        var kek = Argon2id.DeriveKek(credential.Secret, document.Kdf.Salt, ToParameters(document.Kdf));
        try
        {
            return Envelope.TryOpen(kek, document.Wrapped, associatedData: [], out var masterSecret)
                && masterSecret.Length == RepositoryKeys.MasterSecretSize
                ? masterSecret
                : null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    private static KdfParameters ToParameters(KdfDocument kdf) => new(kdf.MemoryKiB, kdf.Iterations, kdf.Parallelism);
}
