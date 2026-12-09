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
/// <remarks>
/// One folder inside is the exception: <see cref="UpdatesFolderName"/>, where "Update now" downloads the MSI and msiexec
/// writes its log (ADR 0017). Users may read it, so it holds nothing secret; nobody but the allowed accounts may change
/// anything in it, so an MSI verified there cannot be swapped before an elevated msiexec runs it.
/// </remarks>
internal static class StateFolder
{
    /// <summary>The folder of the state folder that users may read (<see cref="SecureUpdates"/>).</summary>
    public const string UpdatesFolderName = "Updates";

    /// <summary>What a reader needs; anything more is a right to change the file or folder.</summary>
    private const FileSystemRights ReadRights = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;

    /// <summary>
    /// Creates <paramref name="path"/> if needed and replaces its ACL: no inherited entries, full control for this
    /// process's account (SYSTEM when installed), SYSTEM and Administrators, inherited by everything inside. First it
    /// deletes every file and folder inside that is owned by anyone else or grants access to anyone else (in its
    /// <see cref="UpdatesFolderName"/> folder: that grants anyone else more than reading).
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
        DeleteUntrusted(folder, allowed, untrusted, insideUpdates: false);

        folder.SetAccessControl(Security(serviceAccount, allowed, readableByUsers: false));
        return untrusted;
    }

    /// <summary>
    /// Creates the <see cref="UpdatesFolderName"/> folder at <paramref name="path"/> (inside a folder <see cref="Secure"/>
    /// locked down) if needed and replaces its ACL: no inherited entries, full control for the allowed accounts and read
    /// for Users, inherited by everything inside.
    /// </summary>
    public static void SecureUpdates(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var folder = Directory.CreateDirectory(path);
        using var current = WindowsIdentity.GetCurrent();
        var serviceAccount = current.User!;
        folder.SetAccessControl(Security(serviceAccount, AllowedAccounts(serviceAccount).ToHashSet(), readableByUsers: true));
    }

    private static DirectorySecurity Security(SecurityIdentifier serviceAccount, HashSet<SecurityIdentifier> allowed, bool readableByUsers)
    {
        const InheritanceFlags Inherited = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var security = new DirectorySecurity();
        security.SetOwner(serviceAccount);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in allowed)
        {
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, Inherited, PropagationFlags.None, AccessControlType.Allow));
        }

        if (readableByUsers)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), ReadRights, Inherited, PropagationFlags.None, AccessControlType.Allow));
        }

        return security;
    }

    /// <summary>
    /// Deletes what inside <paramref name="folder"/> is not trusted; recurses into the folders it keeps. Inside the
    /// Updates folder (<paramref name="insideUpdates"/>), everything is held to <see cref="Trust.ReadableByOthers"/>.
    /// </summary>
    private static void DeleteUntrusted(DirectoryInfo folder, HashSet<SecurityIdentifier> allowed, List<string> untrusted, bool insideUpdates)
    {
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo directory)
            {
                var isUpdates = !insideUpdates && string.Equals(directory.Name, UpdatesFolderName, StringComparison.OrdinalIgnoreCase);
                var trust = insideUpdates ? Trust.ReadableByOthers : isUpdates ? Trust.OwnedReadableByOthers : Trust.OwnedPrivate;
                if (IsTrusted(directory.GetAccessControl(), allowed, trust))
                {
                    DeleteUntrusted(directory, allowed, untrusted, insideUpdates || isUpdates);
                    continue;
                }

                untrusted.Add(directory.FullName);
                directory.Delete(recursive: true);
            }
            else if (!IsTrusted(((FileInfo)entry).GetAccessControl(), allowed, insideUpdates ? Trust.ReadableByOthers : Trust.OwnedPrivate))
            {
                untrusted.Add(entry.FullName);
                entry.Attributes = FileAttributes.Normal;
                entry.Delete();
            }
        }
    }

    /// <summary>Whether <paramref name="security"/> is what <paramref name="trust"/> asks of an entry.</summary>
    private static bool IsTrusted(FileSystemSecurity security, HashSet<SecurityIdentifier> allowed, Trust trust)
    {
        var ownerMatters = trust is not Trust.ReadableByOthers;
        var othersMayRead = trust is not Trust.OwnedPrivate;
        return (!ownerMatters || (security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && allowed.Contains(owner)))
            && security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .All(rule => rule.AccessControlType == AccessControlType.Deny
                    || allowed.Contains((SecurityIdentifier)rule.IdentityReference)
                    || (othersMayRead && (rule.FileSystemRights & ~ReadRights) == 0));
    }

    /// <summary>What an entry of the state folder must be to be kept.</summary>
    private enum Trust
    {
        /// <summary>Owned by an allowed account, and no access for anyone else: everything outside the Updates folder.</summary>
        OwnedPrivate,

        /// <summary>Owned by an allowed account, and nothing more than reading for anyone else: the Updates folder itself.</summary>
        OwnedReadableByOthers,

        /// <summary>
        /// Nothing more than reading for anyone else, whoever owns it: inside the Updates folder only the allowed
        /// accounts can create anything (msiexec's log is owned by the administrator who approved the update).
        /// </summary>
        ReadableByOthers,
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
