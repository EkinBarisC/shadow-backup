using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

using Microsoft.Win32.SafeHandles;

using ShadowBackup.FileSystem;

using static ShadowBackup.Windows.NativeMethods;

namespace ShadowBackup.Windows;

/// <summary>
/// Windows file metadata through kernel32 and advapi32: change time and file ID for change detection, entry kinds from
/// reparse tags and attributes, security descriptors, alternate data streams, and junction creation. Every entry is opened as itself (<c>FILE_FLAG_OPEN_REPARSE_POINT</c>), never followed.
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

    /// <summary>
    /// Answers from the attributes alone unless the entry is a reparse point: then its tag tells a symlink, a junction and
    /// a cloud placeholder (<c>IO_REPARSE_TAG_CLOUD*</c>) apart. A placeholder whose data must be recalled (the recall or
    /// offline attributes) is not hydrated. EFS files are those with <c>FILE_ATTRIBUTE_ENCRYPTED</c>.
    /// </summary>
    public EntryKind Classify(string path, FileAttributes attributes)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return attributes.HasFlag(FileAttributes.Encrypted) && !attributes.HasFlag(FileAttributes.Directory) ? EntryKind.Encrypted : EntryKind.Regular;
        }

        using var handle = OpenLink(path, FileReadAttributes);
        if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, out FileAttributeTagInfo tagInfo, (uint)Marshal.SizeOf<FileAttributeTagInfo>()))
        {
            throw new IOException($"Cannot read the reparse tag of '{path}'.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        const uint recall = FileAttributeRecallOnOpen | FileAttributeRecallOnDataAccess | (uint)FileAttributes.Offline;
        return tagInfo.ReparseTag switch
        {
            IoReparseTagSymlink => EntryKind.Symlink,
            IoReparseTagMountPoint => EntryKind.Junction,
            var tag when (tag & IoReparseTagCloudMask) == IoReparseTagCloud =>
                (tagInfo.FileAttributes & recall) != 0 ? EntryKind.CloudPlaceholder : EntryKind.HydratedCloudPlaceholder,
            _ => EntryKind.OtherReparsePoint,
        };
    }

    /// <summary>
    /// Opens with <c>FILE_FLAG_BACKUP_SEMANTICS</c> (so <c>SeBackupPrivilege</c>, where the caller enabled it, grants read
    /// access) and tells the file system not to update the access time for this handle (<c>FILE_BASIC_INFO</c> with
    /// <c>LastAccessTime</c> -1). Where the caller may not write attributes the file is opened for reading only, and the
    /// access time is left to the volume's settings.
    /// </summary>
    public Stream OpenRead(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        const uint flags = FileFlagBackupSemantics | FileFlagSequentialScan | FileFlagOverlapped;
        var handle = CreateFileW(LongPath(path), GenericRead | FileWriteAttributes, FileShareAll, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (handle.IsInvalid && Marshal.GetLastPInvokeError() == ErrorAccessDenied)
        {
            handle.Dispose();
            handle = CreateFileW(LongPath(path), GenericRead, FileShareAll, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        }
        else if (!handle.IsInvalid)
        {
            // Zero leaves a time unchanged; -1 also stops the file system from updating it while this handle is open.
            var keepAccessTime = new FileBasicInfo { LastAccessTime = -1 };
            SetFileInformationByHandle(handle, FileBasicInfoClass, keepAccessTime, (uint)Marshal.SizeOf<FileBasicInfo>());
        }

        if (handle.IsInvalid)
        {
            var failure = Win32Failure(path);
            handle.Dispose();
            throw failure;
        }

        try
        {
            return new FileStream(handle, FileAccess.Read, bufferSize: 0, isAsync: true);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Owner, group and DACL through <c>GetSecurityInfo</c> on the entry itself (never a link's target).</summary>
    public byte[]? ReadSecurityDescriptor(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var handle = CreateFileW(LongPath(path), ReadControl, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw Win32Failure(path);
        }

        var error = GetSecurityInfo(
            handle, SeFileObject, OwnerSecurityInformation | GroupSecurityInformation | DaclSecurityInformation,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor);
        if (error != 0)
        {
            throw Win32Failure(path, error);
        }

        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    /// <summary>
    /// Sets owner, group and DACL exactly as stored (<c>SetKernelObjectSecurity</c>, so no inheritance is recomputed),
    /// after enabling <c>SeRestorePrivilege</c> on the effective token where it is held: with it any owner can be set.
    /// </summary>
    public void WriteSecurityDescriptor(string path, byte[] descriptor)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!IsValidSecurityDescriptor(descriptor))
        {
            throw new IOException($"The stored security descriptor of '{path}' is not valid.");
        }

        TryEnablePrivilege("SeRestorePrivilege");
        using var handle = CreateFileW(LongPath(path), WriteDac | WriteOwner, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw Win32Failure(path);
        }

        // The DACL's auto-inherited flag is kept only when requested through SE_DACL_AUTO_INHERIT_REQ.
        var request = (byte[])descriptor.Clone();
        var control = BitConverter.ToUInt16(request, 2);
        if ((control & SeDaclAutoInherited) != 0)
        {
            BitConverter.TryWriteBytes(request.AsSpan(2), (ushort)(control | SeDaclAutoInheritReq));
        }

        if (!SetKernelObjectSecurity(handle, OwnerSecurityInformation | GroupSecurityInformation | DaclSecurityInformation, request))
        {
            throw Win32Failure(path);
        }
    }

    /// <summary>
    /// Enables a privilege on the thread's impersonation token, or on the process token when the thread is not
    /// impersonating. A privilege the token does not hold stays off; the call that needs it then fails on its own.
    /// </summary>
    private static void TryEnablePrivilege(string name)
    {
        if (!LookupPrivilegeValueW(null, name, out var luid))
        {
            return;
        }

        if (!OpenThreadToken(GetCurrentThread(), TokenAdjustPrivileges | TokenQuery, openAsSelf: true, out var token))
        {
            token.Dispose();
            if (Marshal.GetLastPInvokeError() != ErrorNoToken || !OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out token))
            {
                token.Dispose();
                return;
            }
        }

        using (token)
        {
            var privileges = new TokenPrivileges { PrivilegeCount = 1, Luid = luid, Attributes = SePrivilegeEnabled };
            AdjustTokenPrivileges(token, disableAll: false, privileges, 0, IntPtr.Zero, IntPtr.Zero);
        }
    }

    /// <summary>
    /// Named <c>$DATA</c> streams through <c>FindFirstStreamW</c>/<c>FindNextStreamW</c>, which report <c>:name:$DATA</c>
    /// for each and <c>::$DATA</c> for the main content (left out).
    /// </summary>
    public IReadOnlyList<string> ListStreams(string path) => [.. ListStreamSizes(path).Select(stream => stream.Name)];

    /// <summary>The same listing as <see cref="ListStreams"/>, with the sizes it reports (no stream is opened).</summary>
    public IReadOnlyList<NamedStreamSize> ListStreamSizes(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var names = new List<NamedStreamSize>();
        var find = FindFirstStreamW(LongPath(path), FindStreamInfoStandard, out var data, 0);
        if (find == InvalidHandleValue)
        {
            var error = Marshal.GetLastPInvokeError();
            return error == ErrorHandleEof ? names : throw Win32Failure(path, error);
        }

        try
        {
            do
            {
                if (StreamName(ref data) is { } name)
                {
                    names.Add(new NamedStreamSize(name, data.StreamSize));
                }
            }
            while (FindNextStreamW(find, out data));

            var error = Marshal.GetLastPInvokeError();
            return error == ErrorHandleEof ? names : throw Win32Failure(path, error);
        }
        finally
        {
            FindClose(find);
        }
    }

    /// <summary>The name in <c>:name:$DATA</c>; <see langword="null"/> for the unnamed main stream and any non-<c>$DATA</c> type.</summary>
    private static unsafe string? StreamName(ref Win32FindStreamData data)
    {
        string raw;
        fixed (ushort* name = data.StreamName)
        {
            raw = new string((char*)name);
        }

        const string dataType = ":$DATA";
        return raw.Length > 1 + dataType.Length && raw[0] == ':' && raw.EndsWith(dataType, StringComparison.OrdinalIgnoreCase)
            ? raw[1..^dataType.Length]
            : null;
    }

    /// <summary>Opens <c>path:name</c> like <see cref="OpenRead"/> opens file content: backup semantics, access time kept.</summary>
    public Stream OpenStream(string path, string name)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentException.ThrowIfNullOrEmpty(name);
        return OpenRead($"{path}:{name}");
    }

    /// <summary>Creates or replaces <c>path:name</c>, with backup semantics so streams of folders open like those of files.</summary>
    public Stream CreateStream(string path, string name)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var streamPath = $"{path}:{name}";
        var handle = CreateFileW(LongPath(streamPath), GenericWrite, FileShareRead, IntPtr.Zero, CreateAlways, FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw Win32Failure(streamPath, error);
        }

        return new FileStream(handle, FileAccess.Write, bufferSize: 0);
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

    private static Exception Win32Failure(string path) => Win32Failure(path, Marshal.GetLastPInvokeError());

    private static Exception Win32Failure(string path, int error)
    {
        var message = new Win32Exception(error).Message;
        return error is ErrorAccessDenied or ErrorPrivilegeNotHeld or ErrorInvalidOwner or ErrorInvalidPrimaryGroup
            ? new UnauthorizedAccessException(message)
            : new IOException($"{message} ({path})", error);
    }

    private static DateTimeOffset FromFileTime(long fileTime) => new(DateTime.FromFileTimeUtc(fileTime));
}
