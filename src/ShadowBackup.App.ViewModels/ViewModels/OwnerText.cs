using System.Collections.Concurrent;
using System.Security.Principal;

namespace ShadowBackup.App.ViewModels;

/// <summary>An account in words, for the owner an administrator sees on Home, Plans and Repositories.</summary>
public static class OwnerText
{
    // Asking Windows (or a domain controller) for a name is slow; an account's name does not change while the app runs.
    private static readonly ConcurrentDictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The account name of <paramref name="sid"/> (DOMAIN\user), or the SID itself when Windows cannot name it.</summary>
    public static string Name(string sid)
    {
        ArgumentNullException.ThrowIfNull(sid);
        return Names.GetOrAdd(sid, static sid =>
        {
            try
            {
                return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
            }
            // Not mapped, not a SID, or no domain controller to ask.
            catch (Exception ex) when (ex is SystemException)
            {
                return sid;
            }
        });
    }
}
