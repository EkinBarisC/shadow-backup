using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

using Microsoft.Win32.SafeHandles;

namespace ShadowBackup.Runs;

/// <summary>The kinds of reparse point a backup stores as links (ADR 0014). Any other reparse point is not a link.</summary>
internal enum LinkKind
{
    None,
    Symlink,
    Junction,
}

/// <summary>Reads and creates Windows symlinks and junctions without ever following them.</summary>
internal static partial class Links
{
    private const uint IoReparseTagSymlink = 0xA000000C;
    private const uint IoReparseTagMountPoint = 0xA0000003;
    private const uint FsctlSetReparsePoint = 0x000900A4;
    private const uint FileReadAttributes = 0x80;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int FileAttributeTagInfoClass = 9;

    /// <summary>Whether <paramref name="info"/> is itself a symlink or a junction, judged by its reparse tag.</summary>
    public static LinkKind GetKind(FileSystemInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return LinkKind.None;
        }

        if (!OperatingSystem.IsWindows())
        {
            return info.LinkTarget is null ? LinkKind.None : LinkKind.Symlink;
        }

        using var handle = Open(info.FullName, FileReadAttributes);
        if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, out var tagInfo, Marshal.SizeOf<FileAttributeTagInfo>()))
        {
            throw new IOException($"Cannot read the reparse tag of '{info.FullName}'.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        return tagInfo.ReparseTag switch
        {
            IoReparseTagSymlink => LinkKind.Symlink,
            IoReparseTagMountPoint => LinkKind.Junction,
            _ => LinkKind.None,
        };
    }

    /// <summary>Creates a junction at <paramref name="path"/> (which must not exist) pointing at the absolute folder <paramref name="target"/>.</summary>
    public static void CreateJunction(string path, string target)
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

            using var handle = Open(path, GenericWrite);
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

    private static SafeFileHandle Open(string path, uint access)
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

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass, out FileAttributeTagInfo info, int bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, byte[] inBuffer, int inBufferSize, IntPtr outBuffer, int outBufferSize, out int bytesReturned, IntPtr overlapped);
}
