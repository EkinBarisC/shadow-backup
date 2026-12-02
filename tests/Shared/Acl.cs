using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ShadowBackup.Testing;

/// <summary>Temporary ACL changes on a test folder, undone on dispose.</summary>
[SupportedOSPlatform("windows")]
internal static class Acl
{
    /// <summary>Denies <paramref name="account"/> reading <paramref name="folder"/>'s data (listing it); its owner may still undo it.</summary>
    public static IDisposable Deny(string folder, SecurityIdentifier account) =>
        Change(folder, new FileSystemAccessRule(account, FileSystemRights.ReadData, AccessControlType.Deny));

    /// <summary>Lets <paramref name="account"/> read <paramref name="folder"/> and everything in it.</summary>
    public static IDisposable Allow(string folder, SecurityIdentifier account) =>
        Change(folder, new FileSystemAccessRule(account, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));

    /// <summary>Makes <paramref name="folder"/> readable by SYSTEM and Administrators only (no inheritance); the original ACL comes back on dispose.</summary>
    public static IDisposable OnlyAdministrators(string folder)
    {
        var directory = new DirectoryInfo(folder);
        var original = directory.GetAccessControl().GetSecurityDescriptorBinaryForm();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }

        directory.SetAccessControl(security);
        return new Undo(() =>
        {
            var restored = new DirectorySecurity();
            restored.SetSecurityDescriptorBinaryForm(original);
            directory.SetAccessControl(restored);
        });
    }

    private static Undo Change(string folder, FileSystemAccessRule rule)
    {
        var directory = new DirectoryInfo(folder);
        var security = directory.GetAccessControl();
        security.AddAccessRule(rule);
        directory.SetAccessControl(security);
        return new Undo(() =>
        {
            var restored = directory.GetAccessControl();
            restored.RemoveAccessRule(rule);
            directory.SetAccessControl(restored);
        });
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
