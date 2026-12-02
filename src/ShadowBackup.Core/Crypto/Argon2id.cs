using System.Text;

using NSec.Cryptography;

namespace ShadowBackup.Crypto;

/// <summary>Derives a key-encryption key from a secret with Argon2id via NSec (docs/format.md §4.2).</summary>
internal static class Argon2id
{
    public const int SaltSize = 16;
    public const int KeySize = 32;

    public static byte[] DeriveKek(string secret, ReadOnlySpan<byte> salt, KdfParameters parameters)
    {
        var algorithm = PasswordBasedKeyDerivationAlgorithm.Argon2id(new Argon2Parameters
        {
            DegreeOfParallelism = parameters.Parallelism,
            MemorySize = parameters.MemoryKiB,
            NumberOfPasses = parameters.Iterations,
        });

        var secretBytes = Encoding.UTF8.GetBytes(secret);
        try
        {
            return algorithm.DeriveBytes(secretBytes, salt, KeySize);
        }
        finally
        {
            Array.Clear(secretBytes);
        }
    }
}
