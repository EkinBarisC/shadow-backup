using ShadowBackup.App.Shell;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// A client-side hint of how strong a new repository password looks, from its length and the kinds of characters in it
/// (no word list). The setup wizard and "change password" both show it.
/// </summary>
public static class PasswordStrengths
{
    /// <summary>Length counts most; mixing kinds of characters helps a short password. A passphrase of four words is strong.</summary>
    public static PasswordStrength Of(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (password.Length == 0)
        {
            return PasswordStrength.None;
        }

        var kinds = (password.Any(char.IsLower) ? 1 : 0) + (password.Any(char.IsUpper) ? 1 : 0)
            + (password.Any(char.IsDigit) ? 1 : 0) + (password.Any(c => !char.IsLetterOrDigit(c)) ? 1 : 0);
        return password.Length switch
        {
            >= 16 => PasswordStrength.Strong,
            >= 12 when kinds >= 3 => PasswordStrength.Strong,
            >= 10 => PasswordStrength.Fair,
            >= 8 when kinds >= 3 => PasswordStrength.Fair,
            _ => PasswordStrength.Weak,
        };
    }

    /// <summary>Whether a new password was typed twice the same.</summary>
    public static bool Match(string password, string confirmation)
    {
        ArgumentNullException.ThrowIfNull(password);
        return password.Length > 0 && string.Equals(password, confirmation, StringComparison.Ordinal);
    }

    /// <summary>"Weak", "Fair" or "Strong"; empty for no password.</summary>
    public static string Name(PasswordStrength strength, IStrings strings)
    {
        ArgumentNullException.ThrowIfNull(strings);
        return strength switch
        {
            PasswordStrength.Weak => strings.Text("Setup_PasswordStrength_Weak"),
            PasswordStrength.Fair => strings.Text("Setup_PasswordStrength_Fair"),
            PasswordStrength.Strong => strings.Text("Setup_PasswordStrength_Strong"),
            _ => string.Empty,
        };
    }
}
