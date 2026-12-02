using System.Runtime.InteropServices;

using static ShadowBackup.Windows.NativeMethods;

namespace ShadowBackup.Windows;

/// <summary>Privileges a process enables on its own token once, for example the service's backup privilege.</summary>
public static class ProcessPrivileges
{
    private const int ErrorNotAllAssigned = 1300;

    /// <summary>
    /// Enables <c>SeBackupPrivilege</c> on the process token, so reads opened with backup semantics
    /// (<see cref="WindowsFileSystemMetadata.OpenRead"/>) pass any file's DACL (ADR 0014). The service calls it at startup.
    /// </summary>
    /// <returns>Whether it is now enabled: <see langword="false"/> when the account does not hold it (a standard user).</returns>
    public static bool TryEnableBackupPrivilege() => TryEnable("SeBackupPrivilege");

    /// <summary>Enables the privilege <paramref name="name"/> (for example <c>SeBackupPrivilege</c>) on the process token.</summary>
    /// <returns>Whether it is now enabled: <see langword="false"/> when the token does not hold it.</returns>
    public static bool TryEnable(string name)
    {
        if (!LookupPrivilegeValueW(null, name, out var luid)
            || !OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
        {
            return false;
        }

        using (token)
        {
            var privileges = new TokenPrivileges { PrivilegeCount = 1, Luid = luid, Attributes = SePrivilegeEnabled };

            // Succeeds also when the privilege is not held; ERROR_NOT_ALL_ASSIGNED says so.
            return AdjustTokenPrivileges(token, disableAll: false, privileges, 0, IntPtr.Zero, IntPtr.Zero)
                && Marshal.GetLastPInvokeError() != ErrorNotAllAssigned;
        }
    }
}
