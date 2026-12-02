using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

namespace ShadowBackup.Runs;

/// <summary>
/// A file's metadata as seen before its content is read: what change detection compares and what the tree node stores.
/// <see cref="Ctime"/> and <see cref="FileId"/> are only available on Windows.
/// </summary>
internal sealed partial record FileState(long Size, DateTimeOffset Btime, DateTimeOffset Mtime, DateTimeOffset? Ctime, FileAttributes Attributes, string? FileId)
{
    /// <summary>Reads the metadata without opening the file for reading, so files locked by other programs still answer.</summary>
    /// <exception cref="IOException">The file is gone or its metadata cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file's metadata is denied.</exception>
    public static FileState Read(FileInfo file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!OperatingSystem.IsWindows())
        {
            file.Refresh();
            return new FileState(file.Length, Utc(file.CreationTimeUtc), Utc(file.LastWriteTimeUtc), null, file.Attributes, null);
        }

        using var handle = NativeMethods.CreateFileW(
            LongPath(file.FullName),
            NativeMethods.FileReadAttributes,
            FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero,
            FileMode.Open,
            NativeMethods.FileFlagBackupSemantics | NativeMethods.FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw Win32Failure(file.FullName);
        }

        if (!NativeMethods.GetFileInformationByHandleEx(handle, NativeMethods.FileBasicInfoClass, out var basic, (uint)Marshal.SizeOf<NativeMethods.FileBasicInfo>())
            || !NativeMethods.GetFileInformationByHandle(handle, out var info))
        {
            throw Win32Failure(file.FullName);
        }

        var fileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        return new FileState(
            Size: ((long)info.FileSizeHigh << 32) | info.FileSizeLow,
            Btime: FromFileTime(basic.CreationTime),
            Mtime: FromFileTime(basic.LastWriteTime),
            Ctime: FromFileTime(basic.ChangeTime),
            Attributes: (FileAttributes)basic.FileAttributes,
            FileId: "0x" + fileIndex.ToString("x16", CultureInfo.InvariantCulture));
    }

    private static string LongPath(string path) =>
        path.Length < 260 || path.StartsWith(@"\\", StringComparison.Ordinal) ? path : @"\\?\" + path;

    private static Exception Win32Failure(string path)
    {
        var error = Marshal.GetLastPInvokeError();
        var message = new Win32Exception(error).Message;
        return error is 5 ? new UnauthorizedAccessException(message) : new IOException($"{message} ({path})", error);
    }

    private static DateTimeOffset FromFileTime(long fileTime) => new(DateTime.FromFileTimeUtc(fileTime));

    private static DateTimeOffset Utc(DateTime utc) => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

    private static partial class NativeMethods
    {
        public const uint FileReadAttributes = 0x80;
        public const uint FileFlagBackupSemantics = 0x02000000;
        public const uint FileFlagOpenReparsePoint = 0x00200000;
        public const int FileBasicInfoClass = 0;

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

        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        public static partial SafeFileHandle CreateFileW(
            string fileName, uint desiredAccess, FileShare shareMode, IntPtr securityAttributes, FileMode creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass, out FileBasicInfo information, uint bufferSize);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);
    }
}
