using System.Security.Cryptography;
using System.Text;

namespace ShadowBackup.Crypto;

/// <summary>The subkeys derived from the master secret with HKDF-SHA256 (docs/format.md §4.1).</summary>
internal sealed class RepositoryKeys
{
    public const int MasterSecretSize = 32;
    private const int SubkeySize = 32;

    private RepositoryKeys(byte[] encKey, byte[] macKey, byte[] gearSeed)
    {
        EncKey = encKey;
        MacKey = macKey;
        GearSeed = gearSeed;
    }

    /// <summary>AES-256-GCM key for every encrypted object.</summary>
    public byte[] EncKey { get; }

    /// <summary>HMAC-SHA256 key for Blob IDs.</summary>
    public byte[] MacKey { get; }

    /// <summary>Seed for the FastCDC gear table.</summary>
    public byte[] GearSeed { get; }

    /// <summary>Zeroes every subkey (when the repository is disposed).</summary>
    public void Clear()
    {
        CryptographicOperations.ZeroMemory(EncKey);
        CryptographicOperations.ZeroMemory(MacKey);
        CryptographicOperations.ZeroMemory(GearSeed);
    }

    public static byte[] NewMasterSecret() => RandomNumberGenerator.GetBytes(MasterSecretSize);

    /// <param name="masterSecret">The unwrapped master secret (IKM).</param>
    /// <param name="repositoryId">The repository ID; the salt is the UTF-8 of its lowercase "D" form, as written in the marker.</param>
    public static RepositoryKeys Derive(ReadOnlySpan<byte> masterSecret, Guid repositoryId)
    {
        var salt = Encoding.UTF8.GetBytes(repositoryId.ToString("D"));
        return new RepositoryKeys(
            Subkey(masterSecret, salt, "sb/v1/enc"),
            Subkey(masterSecret, salt, "sb/v1/blob-id"),
            Subkey(masterSecret, salt, "sb/v1/gear"));
    }

    private static byte[] Subkey(ReadOnlySpan<byte> masterSecret, ReadOnlySpan<byte> salt, string label)
    {
        var subkey = new byte[SubkeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, masterSecret, subkey, salt, Encoding.UTF8.GetBytes(label));
        return subkey;
    }
}
