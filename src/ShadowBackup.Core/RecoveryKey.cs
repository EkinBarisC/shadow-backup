using System.Security.Cryptography;
using System.Text;

namespace ShadowBackup;

/// <summary>
/// A Recovery key: 32 random bytes that open the Repository when the password is lost (docs/format.md §4.3).
/// Shown as 8 groups of 7 base32 characters; the last 3 bytes encoded are a checksum, so typos are caught before unlocking.
/// </summary>
public sealed class RecoveryKey
{
    /// <summary>Size of the secret in bytes.</summary>
    internal const int SecretSize = 32;

    private const int ChecksumSize = 3;
    private const int GroupLength = 7;
    private const int GroupCount = 8;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private readonly byte[] _secret;

    private RecoveryKey(byte[] secret) => _secret = secret;

    /// <summary>The raw secret fed to Argon2id.</summary>
    internal ReadOnlySpan<byte> Secret => _secret;

    /// <summary>Generates a new random recovery key.</summary>
    internal static RecoveryKey Generate() => new(RandomNumberGenerator.GetBytes(SecretSize));

    /// <summary>
    /// Parses the displayed form. Case, spaces and hyphens are ignored; the commonly confused digits
    /// <c>0</c>, <c>1</c> and <c>8</c> are read as <c>O</c>, <c>I</c> and <c>B</c>.
    /// </summary>
    /// <exception cref="FormatException">The text is not a recovery key or its checksum does not match (a typo).</exception>
    public static RecoveryKey Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var symbols = new StringBuilder(GroupLength * GroupCount);
        foreach (var c in text)
        {
            if (c is '-' || char.IsWhiteSpace(c))
            {
                continue;
            }

            symbols.Append(char.ToUpperInvariant(c) switch
            {
                '0' => 'O',
                '1' => 'I',
                '8' => 'B',
                var upper => upper,
            });
        }

        if (symbols.Length != GroupLength * GroupCount)
        {
            throw new FormatException($"A recovery key has {GroupCount} groups of {GroupLength} characters.");
        }

        var bytes = new byte[SecretSize + ChecksumSize];
        var buffer = 0;
        var bits = 0;
        var index = 0;
        for (var i = 0; i < symbols.Length; i++)
        {
            var value = Alphabet.IndexOf(symbols[i], StringComparison.Ordinal);
            if (value < 0)
            {
                throw new FormatException($"'{symbols[i]}' is not a recovery key character.");
            }

            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes[index++] = (byte)(buffer >> bits);
                buffer &= (1 << bits) - 1;
            }
        }

        var secret = bytes[..SecretSize];
        if (!CryptographicOperations.FixedTimeEquals(bytes.AsSpan(SecretSize), Checksum(secret)))
        {
            CryptographicOperations.ZeroMemory(secret);
            throw new FormatException("The recovery key is mistyped: its checksum does not match.");
        }

        CryptographicOperations.ZeroMemory(bytes);
        return new RecoveryKey(secret);
    }

    /// <summary>The printable form, for example <c>ABCDEFG-HIJKLMN-...</c> (8 groups). Show it to the user once.</summary>
    public string ToDisplayString()
    {
        var bytes = new byte[SecretSize + ChecksumSize];
        _secret.CopyTo(bytes, 0);
        Checksum(_secret).CopyTo(bytes, SecretSize);

        var text = new StringBuilder((GroupLength + 1) * GroupCount);
        var buffer = 0;
        var bits = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                if (text.Length > 0 && (text.Length + 1) % (GroupLength + 1) == 0)
                {
                    text.Append('-');
                }

                text.Append(Alphabet[(buffer >> bits) & 31]);
            }

            buffer &= (1 << bits) - 1;
        }

        CryptographicOperations.ZeroMemory(bytes);
        return text.ToString();
    }

    /// <summary>Never reveals the secret.</summary>
    public override string ToString() => "Recovery key";

    private static byte[] Checksum(ReadOnlySpan<byte> secret) => SHA256.HashData(secret)[..ChecksumSize];
}
