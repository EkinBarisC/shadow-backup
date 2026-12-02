using System.Security.AccessControl;
using System.Security.Principal;

namespace ShadowBackup.Service;

/// <summary>
/// Locks a folder of the service's state down to the service account, SYSTEM and Administrators (ADR 0012). The state
/// database holds DPAPI-protected master keys and the entropy that goes with them; <c>%ProgramData%</c> lets standard
/// users create and read folders, so nothing under it is trusted until its ACL is replaced.
/// </summary>
internal static class StateFolder
{
    /// <summary>
    /// Creates <paramref name="path"/> if needed and replaces its ACL: no inherited entries, full control for this
    /// process's account (SYSTEM when installed), SYSTEM and Administrators, inherited by everything inside.
    /// </summary>
    public static void Secure(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var folder = Directory.CreateDirectory(path);

        using var current = WindowsIdentity.GetCurrent();
        var serviceAccount = current.User!;
        var security = new DirectorySecurity();
        security.SetOwner(serviceAccount);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in AllowedAccounts(serviceAccount))
        {
            security.AddAccessRule(new FileSystemAccessRule(
                account,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        folder.SetAccessControl(security);
    }

    private static IEnumerable<SecurityIdentifier> AllowedAccounts(SecurityIdentifier serviceAccount)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        yield return serviceAccount;
        if (serviceAccount != system)
        {
            yield return system;
        }

        yield return new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
    }
}
