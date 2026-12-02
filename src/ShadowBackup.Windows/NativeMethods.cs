using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

namespace ShadowBackup.Windows;

/// <summary>The kernel32 calls behind <see cref="WindowsFileSystemMetadata"/>.</summary>
internal static partial class NativeMethods
{
    public const uint FileReadAttributes = 0x80;
    public const uint GenericWrite = 0x40000000;
    public const uint GenericRead = 0x80000000;
    public const uint FileWriteAttributes = 0x100;
    public const uint FileFlagSequentialScan = 0x08000000;
    public const uint FileFlagOverlapped = 0x40000000;
    public const uint FileShareAll = 0x7;
    public const uint FileShareRead = 0x1;
    public const uint OpenExisting = 3;
    public const uint FileFlagBackupSemantics = 0x02000000;
    public const uint FileFlagOpenReparsePoint = 0x00200000;
    public const int FileBasicInfoClass = 0;
    public const int FileAttributeTagInfoClass = 9;
    public const uint IoReparseTagSymlink = 0xA000000C;
    public const uint IoReparseTagMountPoint = 0xA0000003;
    public const uint FsctlSetReparsePoint = 0x000900A4;
    public const int ErrorAccessDenied = 5;
    public const int ErrorPrivilegeNotHeld = 1314;
    public const int ErrorInvalidOwner = 1307;
    public const int ErrorInvalidPrimaryGroup = 1308;
    public const int ErrorNoToken = 1008;
    public const uint IoReparseTagCloudMask = 0xFFFF0FFF;
    public const uint IoReparseTagCloud = 0x9000001A;
    public const uint FileAttributeRecallOnOpen = 0x00040000;
    public const uint FileAttributeRecallOnDataAccess = 0x00400000;
    public const uint ReadControl = 0x00020000;
    public const uint WriteDac = 0x00040000;
    public const uint WriteOwner = 0x00080000;
    public const uint OwnerSecurityInformation = 0x1;
    public const uint GroupSecurityInformation = 0x2;
    public const uint DaclSecurityInformation = 0x4;
    public const int SeFileObject = 1;
    public const ushort SeDaclAutoInheritReq = 0x0100;
    public const ushort SeDaclAutoInherited = 0x0400;
    public const uint TokenAdjustPrivileges = 0x20;
    public const uint TokenQuery = 0x8;
    public const uint SePrivilegeEnabled = 0x2;
    public const uint CreateAlways = 2;
    public const int FindStreamInfoStandard = 0;
    public const int ErrorHandleEof = 38;
    public static readonly IntPtr InvalidHandleValue = new(-1);

    /// <summary>WIN32_FIND_STREAM_DATA: the stream size, then its name (<c>:name:$DATA</c>) as NUL-terminated UTF-16 in MAX_PATH + 36 characters.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct Win32FindStreamData
    {
        public long StreamSize;
        public fixed ushort StreamName[296];
    }

    /// <summary>TOKEN_PRIVILEGES with one LUID_AND_ATTRIBUTES (a LUID is 4-byte aligned).</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public long Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass, out FileBasicInfo information, uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass, out FileAttributeTagInfo information, uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetFileInformationByHandle(SafeFileHandle file, int fileInformationClass, in FileBasicInfo information, uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    /// <summary>Returns a Win32 error code (not through GetLastError); the descriptor is freed with <see cref="LocalFree"/>.</summary>
    [LibraryImport("advapi32.dll")]
    public static partial int GetSecurityInfo(
        SafeFileHandle handle, int objectType, uint securityInformation, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr securityDescriptor);

    [LibraryImport("advapi32.dll")]
    public static partial uint GetSecurityDescriptorLength(IntPtr securityDescriptor);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsValidSecurityDescriptor(byte[] securityDescriptor);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetKernelObjectSecurity(SafeFileHandle handle, uint securityInformation, byte[] securityDescriptor);

    [LibraryImport("kernel32.dll")]
    public static partial IntPtr LocalFree(IntPtr memory);

    [LibraryImport("kernel32.dll")]
    public static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    public static partial IntPtr GetCurrentThread();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenProcessToken(IntPtr process, uint desiredAccess, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenThreadToken(IntPtr thread, uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool LookupPrivilegeValueW(string? systemName, string name, out long luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AdjustTokenPrivileges(
        SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, in TokenPrivileges newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    /// <summary>Returns <see cref="InvalidHandleValue"/> on failure (<see cref="ErrorHandleEof"/>: the entry has no streams); close with <see cref="FindClose"/>.</summary>
    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial IntPtr FindFirstStreamW(string fileName, int infoLevel, out Win32FindStreamData findStreamData, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindNextStreamW(IntPtr findStream, out Win32FindStreamData findStreamData);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindClose(IntPtr findFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeviceIoControl(
        SafeFileHandle device, uint ioControlCode, byte[] inBuffer, int inBufferSize, IntPtr outBuffer, int outBufferSize, out int bytesReturned, IntPtr overlapped);
}
