using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

using Microsoft.Win32.SafeHandles;

using ShadowBackup.FileSystem;

using static ShadowBackup.Windows.NativeMethods;

namespace ShadowBackup.Windows;

/// <summary>
/// Windows file metadata through kernel32: change time and file ID for change detection, symlink and junction reparse
/// tags, and junction creation. Every entry is opened as itself (<c>FILE_FLAG_OPEN_REPARSE_POINT</c>), never followed.
/// </summary>
public sealed class WindowsFileSystemMetadata : IFileSystemMetadata
{
    public static WindowsFileSystemMetadata Instance { get; } = new();

    private WindowsFileSystemMetadata()
    {
    }

    public FileMetadata Read(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var handle = CreateFileW(LongPath(path), FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw Win32Failure(path);
        }

        if (!GetFileInformationByHandleEx(handle, FileBasicInfoClass, out FileBasicInfo basic, (uint)Marshal.SizeOf<FileBasicInfo>())
            || !GetFileInformationByHandle(handle, out var info))
        {
            throw Win32Failure(path);
        }

        return new FileMetadata(
            Size: ((long)info.FileSizeHigh << 32) | info.FileSizeLow,
            Created: FromFileTime(basic.CreationTime),
            Modified: FromFileTime(basic.LastWriteTime),
            Changed: FromFileTime(basic.ChangeTime),
            Attributes: (FileAttributes)basic.FileAttributes,
            FileId: ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
    }

    public LinkKind GetLinkKind(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        // An entry that is not a reparse point has no tag, so it is not a link either.
        using var handle = OpenLink(path, FileReadAttributes);
        if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, out FileAttributeTagInfo tagInfo, (uint)Marshal.SizeOf<FileAttributeTagInfo>()))
        {
            throw new IOException($"Cannot read the reparse tag of '{path}'.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        return tagInfo.ReparseTag switch
        {
            IoReparseTagSymlink => LinkKind.Symlink,
            IoReparseTagMountPoint => LinkKind.Junction,
            _ => LinkKind.None,
        };
    }

    public void CreateJunction(string path, string target)
    {
        ArgumentNullException.ThrowIfNull(target);
        Directory.CreateDirectory(path);
        try
        {
            var substituteName = target.StartsWith(@"\??\", StringComparison.Ordinal) ? target : @"\??\" + target;
            var substitute = Encoding.Unicode.GetBytes(substituteName);
            var print = Encoding.Unicode.GetBytes(target);

            // REPARSE_DATA_BUFFER for a mount point: tag, data length, reserved, four name offsets/lengths, then both
            // names, each NUL-terminated.
            var pathBufferLength = substitute.Length + 2 + print.Length + 2;
            var buffer = new byte[8 + 8 + pathBufferLength];
            BitConverter.TryWriteBytes(buffer.AsSpan(0), IoReparseTagMountPoint);
            BitConverter.TryWriteBytes(buffer.AsSpan(4), checked((ushort)(8 + pathBufferLength)));
            BitConverter.TryWriteBytes(buffer.AsSpan(8), (ushort)0);
            BitConverter.TryWriteBytes(buffer.AsSpan(10), checked((ushort)substitute.Length));
            BitConverter.TryWriteBytes(buffer.AsSpan(12), checked((ushort)(substitute.Length + 2)));
            BitConverter.TryWriteBytes(buffer.AsSpan(14), checked((ushort)print.Length));
            substitute.CopyTo(buffer, 16);
            print.CopyTo(buffer, 16 + substitute.Length + 2);

            using var handle = OpenLink(path, GenericWrite);
            if (!DeviceIoControl(handle, FsctlSetReparsePoint, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            {
                throw new IOException($"Cannot create the junction '{path}'.", new Win32Exception(Marshal.GetLastPInvokeError()));
            }
        }
        catch
        {
            Directory.Delete(path);
            throw;
        }
    }

    private static SafeFileHandle OpenLink(string path, uint access)
    {
        var handle = CreateFileW(path, access, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = new Win32Exception(Marshal.GetLastPInvokeError());
            handle.Dispose();
            throw new IOException($"Cannot open '{path}': {error.Message}", error);
        }

        return handle;
    }

    private static string LongPath(string path) =>
        path.Length < 260 || path.StartsWith(@"\\", StringComparison.Ordinal) ? path : @"\\?\" + path;

    private static Exception Win32Failure(string path)
    {
        var error = Marshal.GetLastPInvokeError();
        var message = new Win32Exception(error).Message;
        return error is ErrorAccessDenied ? new UnauthorizedAccessException(message) : new IOException($"{message} ({path})", error);
    }

    private static DateTimeOffset FromFileTime(long fileTime) => new(DateTime.FromFileTimeUtc(fileTime));
}
