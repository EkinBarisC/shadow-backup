using System.Text;

namespace ShadowBackup;

/// <summary>A secret that opens a Repository by unwrapping its master key from a key file: a password or a Recovery key.</summary>
public sealed class Credential
{
    private readonly byte[] _secret;

    private Credential(CredentialKind kind, byte[] secret)
    {
        Kind = kind;
        _secret = secret;
    }

    internal CredentialKind Kind { get; }

    /// <summary>The secret as fed to Argon2id: UTF-8 of the NFC-normalized password, or the recovery key's 32 bytes.</summary>
    internal ReadOnlySpan<byte> Secret => _secret;

    /// <summary>A password credential. The text is NFC-normalized so the same password typed on any system opens the repository.</summary>
    /// <exception cref="ArgumentException">The password is empty.</exception>
    public static Credential FromPassword(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        return new Credential(CredentialKind.Password, Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC)));
    }

    /// <summary>A recovery-key credential.</summary>
    public static Credential FromRecoveryKey(RecoveryKey recoveryKey)
    {
        ArgumentNullException.ThrowIfNull(recoveryKey);
        return new Credential(CredentialKind.Recovery, recoveryKey.Secret.ToArray());
    }

    /// <summary>A recovery-key credential from its printed form.</summary>
    /// <exception cref="FormatException">The text is not a recovery key or is mistyped (see <see cref="RecoveryKey.Parse"/>).</exception>
    public static Credential FromRecoveryKey(string recoveryKey) => FromRecoveryKey(RecoveryKey.Parse(recoveryKey));

    /// <summary>Never reveals the secret.</summary>
    public override string ToString() => $"{Kind} credential";
}

/// <summary>Which kind of key file a credential opens (the key file's <c>kind</c>).</summary>
internal enum CredentialKind
{
    Password,
    Recovery,
}

internal static class CredentialKindExtensions
{
    public static string ToFormatString(this CredentialKind kind) => kind switch
    {
        CredentialKind.Password => "password",
        CredentialKind.Recovery => "recovery",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
