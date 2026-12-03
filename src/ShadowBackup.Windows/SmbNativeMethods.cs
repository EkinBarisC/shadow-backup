using System.Runtime.InteropServices;

namespace ShadowBackup.Windows;

/// <summary>The mpr.dll calls behind <see cref="SmbStorageBackend"/>, and the Win32 errors it classifies.</summary>
internal static partial class SmbNativeMethods
{
    public const uint ResourceTypeDisk = 1;

    // Win32 error codes (winerror.h) that SMB file operations and WNet calls report.
    public const int ErrorAccessDenied = 5;
    public const int ErrorRemoteNotListening = 51;
    public const int ErrorBadNetPath = 53;
    public const int ErrorUnexpectedNetworkError = 59;
    public const int ErrorNetworkNameDeleted = 64;
    public const int ErrorBadNetName = 67;
    public const int ErrorInvalidPassword = 86;
    public const int ErrorSemaphoreTimeout = 121;
    public const int ErrorVirtualCircuitDisconnected = 240;
    public const int ErrorNoNetOrBadPath = 1203;
    public const int ErrorSessionCredentialConflict = 1219;
    public const int ErrorNoNetwork = 1222;
    public const int ErrorNetworkUnreachable = 1231;
    public const int ErrorHostUnreachable = 1232;
    public const int ErrorConnectionAborted = 1236;
    public const int ErrorLogonFailure = 1326;
    public const int ErrorAccountRestriction = 1327;
    public const int ErrorInvalidLogonHours = 1328;
    public const int ErrorInvalidWorkstation = 1329;
    public const int ErrorPasswordExpired = 1330;
    public const int ErrorAccountDisabled = 1331;
    public const int ErrorLogonTypeNotGranted = 1385;
    public const int ErrorPasswordMustChange = 1907;
    public const int ErrorAccountLockedOut = 1909;
    public const int ErrorNotConnected = 2250;

    [StructLayout(LayoutKind.Sequential)]
    public struct NetResource
    {
        public uint Scope;
        public uint Type;
        public uint DisplayType;
        public uint Usage;
        public IntPtr LocalName;
        public IntPtr RemoteName;
        public IntPtr Comment;
        public IntPtr Provider;
    }

    [LibraryImport("mpr.dll", EntryPoint = "WNetAddConnection2W", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int WNetAddConnection2(ref NetResource resource, string? password, string? userName, uint flags);

    [LibraryImport("mpr.dll", EntryPoint = "WNetCancelConnection2W", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int WNetCancelConnection2(string name, uint flags, [MarshalAs(UnmanagedType.Bool)] bool force);
}
