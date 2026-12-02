using System.Security.AccessControl;
using System.Security.Principal;

namespace ShadowBackup.Service;

/// <summary>
/// Locks a folder of the service's state down to the service account, SYSTEM and Administrators (ADR 0012). The state
/// database holds DPAPI-protected master keys and the entropy that goes with them; <c>%ProgramData%</c> lets standard
/// users create and read folders, so nothing under it is trusted until its ACL is replaced. Anything inside that a
/// standard user could have planted or read before (a <c>keystore.entropy</c>, a <c>state.db</c>, a Vss.Net marker) is
/// deleted when the folder is locked down: it is never trusted, and never left open to them.
/// </summary>
internal static class StateFolder
{
    /// <summary>
    /// Creates <paramref name="path"/> if needed and replaces its ACL: no inherited entries, full control for this
    /// process's account (SYSTEM when installed), SYSTEM and Administrators, inherited by everything inside. First it
    /// deletes every file and folder inside that is owned by anyone else or grants access to anyone else.
    /// </summary>
    /// <returns>The paths it deleted as untrusted.</returns>
    public static IReadOnlyList<string> Secure(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var folder = Directory.CreateDirectory(path);

        using var current = WindowsIdentity.GetCurrent();
        var serviceAccount = current.User!;
        var allowed = AllowedAccounts(serviceAccount).ToHashSet();

        // Before the folder's ACL changes, which would hide what children inherited from the user-writable parent.
        var untrusted = new List<string>();
        DeleteUntrusted(folder, allowed, untrusted);

        var security = new DirectorySecurity();
        security.SetOwner(serviceAccount);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in allowed)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                account,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        folder.SetAccessControl(security);
        return untrusted;
    }

    /// <summary>Deletes what inside <paramref name="folder"/> is not trusted; recurses into the folders it keeps.</summary>
    private static void DeleteUntrusted(DirectoryInfo folder, HashSet<SecurityIdentifier> allowed, List<string> untrusted)
    {
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo directory)
            {
                if (IsTrusted(directory.GetAccessControl(), allowed))
                {
                    DeleteUntrusted(directory, allowed, untrusted);
                    continue;
                }

                untrusted.Add(directory.FullName);
                directory.Delete(recursive: true);
            }
            else if (!IsTrusted(((FileInfo)entry).GetAccessControl(), allowed))
            {
                untrusted.Add(entry.FullName);
                entry.Attributes = FileAttributes.Normal;
                entry.Delete();
            }
        }
    }

    /// <summary>Owned by an allowed account, and no access granted to anyone else.</summary>
    private static bool IsTrusted(FileSystemSecurity security, HashSet<SecurityIdentifier> allowed) =>
        security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner
        && allowed.Contains(owner)
        && security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .All(rule => rule.AccessControlType == AccessControlType.Deny || allowed.Contains((SecurityIdentifier)rule.IdentityReference));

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
