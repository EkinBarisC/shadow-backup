using System.Text;

namespace ShadowBackup;

/// <summary>A secret that opens a Repository by unwrapping its master key from a key file.</summary>
public sealed class Credential
{
    private Credential(CredentialKind kind, string secret)
    {
        Kind = kind;
        Secret = secret;
    }

    internal CredentialKind Kind { get; }

    /// <summary>The secret as fed to Argon2id (UTF-8 of the NFC-normalized text).</summary>
    internal string Secret { get; }

    /// <summary>A password credential. The text is NFC-normalized so the same password typed on any system opens the repository.</summary>
    /// <exception cref="ArgumentException">The password is empty.</exception>
    public static Credential FromPassword(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        return new Credential(CredentialKind.Password, password.Normalize(NormalizationForm.FormC));
    }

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
