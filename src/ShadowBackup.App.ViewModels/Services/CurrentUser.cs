using System.Security.Principal;

namespace ShadowBackup.App.Services;

/// <summary>The account the app runs as: what "mine" means for plans, runs and repositories the service reports.</summary>
public static class CurrentUser
{
    private static readonly Lazy<string> SidValue = new(() =>
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? string.Empty;
    });

    /// <summary>The user's SID ("S-1-5-21-…").</summary>
    public static string Sid => SidValue.Value;

    /// <summary>Whether <paramref name="ownerSid"/> (a plan's, run's or repository's owner) is this user.</summary>
    public static bool Owns(string? ownerSid) => string.Equals(ownerSid, Sid, StringComparison.OrdinalIgnoreCase);
}
