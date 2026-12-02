using System.Security.Cryptography;
using System.Text;

namespace ShadowBackup.Service.State;

/// <summary>
/// The DPAPI key store: protects master keys and share credentials with <see cref="DataProtectionScope.LocalMachine"/>
/// plus per-install entropy kept beside the database. The machine scope lets the service unprotect them with nobody
/// logged in; the entropy file, readable only through the locked-down state folder, keeps other processes on this
/// machine from doing the same with a copy of the database. A copy taken to another machine is useless.
/// </summary>
internal sealed class KeyProtector(ServiceSettings settings)
{
    /// <summary>The per-install entropy file in the state folder.</summary>
    public const string EntropyFileName = "keystore.entropy";

    private const int EntropySize = 32;

    private readonly Lock _gate = new();
    private byte[]? _entropy;

    /// <summary>Protects <paramref name="secret"/>. The temporary copy DPAPI needs is zeroed.</summary>
    public byte[] Protect(ReadOnlySpan<byte> secret)
    {
        var copy = secret.ToArray();
        try
        {
            return ProtectedData.Protect(copy, Entropy(), DataProtectionScope.LocalMachine);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    /// <summary>The secret <see cref="Protect"/> protected. The caller zeroes it when done.</summary>
    /// <exception cref="CryptographicException">The data was protected on another machine or with another install's entropy.</exception>
    public byte[] Unprotect(byte[] protectedSecret) =>
        ProtectedData.Unprotect(protectedSecret, Entropy(), DataProtectionScope.LocalMachine);

    /// <summary>Protects a share's user name and password together.</summary>
    public byte[] ProtectShareCredential(string userName, string password)
    {
        var plain = Encoding.UTF8.GetBytes($"{userName}\0{password}");
        try
        {
            return Protect(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>The user name and password <see cref="ProtectShareCredential"/> protected.</summary>
    public (string UserName, string Password) UnprotectShareCredential(byte[] protectedCredential)
    {
        var plain = Unprotect(protectedCredential);
        try
        {
            var text = Encoding.UTF8.GetString(plain);
            var separator = text.IndexOf('\0', StringComparison.Ordinal);
            return (text[..separator], text[(separator + 1)..]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private byte[] Entropy()
    {
        lock (_gate)
        {
            return _entropy ??= LoadOrCreateEntropy(Path.Combine(settings.DataDirectory, EntropyFileName));
        }
    }

    private static byte[] LoadOrCreateEntropy(string path)
    {
        if (File.Exists(path))
        {
            return File.ReadAllBytes(path);
        }

        var entropy = RandomNumberGenerator.GetBytes(EntropySize);
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(entropy);
            file.Flush(flushToDisk: true);
            return entropy;
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another instance created it first; use theirs.
            return File.ReadAllBytes(path);
        }
    }
}
