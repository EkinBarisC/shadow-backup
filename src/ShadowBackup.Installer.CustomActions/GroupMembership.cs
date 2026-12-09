using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

using WixToolset.Dtf.WindowsInstaller;

namespace ShadowBackup.Installer.CustomActions;

/// <summary>Custom actions about the installing user's membership in "Shadow Backup Users".</summary>
public static class GroupMembership
{
    /// <summary>The local group whose members may use the service (ADR 0008).</summary>
    public const string GroupName = "Shadow Backup Users";

    /// <summary>Set to 1 when the installing user is not yet a member, so this install adds them.</summary>
    public const string AddsMemberProperty = "SHADOWBACKUP_ADDS_MEMBER";

    private const int NerrSuccess = 0;
    private const int ErrorMoreData = 234;
    private const int NerrGroupNotFound = 2220;
    private const int ErrorNoSuchAlias = 1376;
    private const int MaxPreferredLength = -1;

    /// <summary>
    /// Sets <see cref="AddsMemberProperty"/> when the user running the install (<c>UserSID</c>) is not a member of the
    /// group, or the group does not exist yet. Immediate, in both sequences: the finish page reads it in the UI
    /// sequence, and a silent install has only the execute sequence.
    /// </summary>
    [CustomAction]
    public static ActionResult CheckInstallingUserMembership(Session session)
    {
        if (session is null)
        {
            throw new ArgumentNullException(nameof(session));
        }

        var user = session["UserSID"];
        try
        {
            var member = !string.IsNullOrEmpty(user) && IsMember(new SecurityIdentifier(user));
            session[AddsMemberProperty] = member ? string.Empty : "1";
            session.Log($"{user} is {(member ? "already" : "not yet")} a member of '{GroupName}'.");
        }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException)
        {
            // Only the finish page's hint depends on this: never fail the install over it.
            session[AddsMemberProperty] = "1";
            session.Log($"Could not read the members of '{GroupName}': {ex.Message}");
        }

        return ActionResult.Success;
    }

    private static bool IsMember(SecurityIdentifier user)
    {
        IntPtr buffer = IntPtr.Zero;
        IntPtr resume = IntPtr.Zero;
        try
        {
            while (true)
            {
                var status = NetLocalGroupGetMembers(null, GroupName, 0, out buffer, MaxPreferredLength, out var read, out _, ref resume);
                if (status is NerrGroupNotFound or ErrorNoSuchAlias)
                {
                    return false;
                }

                if (status is not (NerrSuccess or ErrorMoreData))
                {
                    throw new Win32Exception(status);
                }

                for (var i = 0; i < read; i++)
                {
                    var sid = Marshal.ReadIntPtr(buffer, i * IntPtr.Size);
                    if (new SecurityIdentifier(sid) == user)
                    {
                        return true;
                    }
                }

                _ = NetApiBufferFree(buffer);
                buffer = IntPtr.Zero;
                if (status == NerrSuccess)
                {
                    return false;
                }
            }
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                _ = NetApiBufferFree(buffer);
            }
        }
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NetLocalGroupGetMembers(
        string? serverName, string groupName, int level, out IntPtr buffer, int preferredMaxLength, out int entriesRead, out int totalEntries, ref IntPtr resumeHandle);

    [DllImport("netapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
