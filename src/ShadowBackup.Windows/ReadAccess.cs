using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

using Microsoft.Win32.SafeHandles;

using ShadowBackup.FileSystem;

namespace ShadowBackup.Windows;

/// <summary>
/// Whether an account may read a file or folder, decided by Windows' own <c>AccessCheck</c> against the entry's
/// security descriptor (ADR 0008). The service, which can read everything, asks this on behalf of a standard user:
/// when the user saves a plan (each source) and, with an S4U token, for every entry a run reads.
/// </summary>
public static partial class ReadAccess
{
    // FILE_GENERIC_READ: read data (list a folder), attributes, extended attributes, the descriptor, synchronize.
    private const uint FileGenericRead = 0x00120089;
    private const uint FileGenericWrite = 0x00120116;
    private const uint FileGenericExecute = 0x001200A0;
    private const uint FileAllAccess = 0x001F01FF;

    /// <summary>
    /// Whether <paramref name="token"/> is granted read access (<c>FILE_GENERIC_READ</c>; for a folder, listing it) by
    /// <paramref name="securityDescriptor"/>.
    /// </summary>
    /// <param name="token">An impersonation or identification token of the account, with TOKEN_QUERY access.</param>
    /// <param name="securityDescriptor">The entry's self-relative descriptor with owner, group and DACL
    /// (<see cref="WindowsFileSystemMetadata.ReadSecurityDescriptor"/>).</param>
    /// <exception cref="Win32Exception">The check itself failed, for example a primary token or a malformed descriptor.</exception>
    public static bool IsGranted(SafeAccessTokenHandle token, byte[] securityDescriptor)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(securityDescriptor);

        var mapping = new GenericMapping
        {
            GenericRead = FileGenericRead,
            GenericWrite = FileGenericWrite,
            GenericExecute = FileGenericExecute,
            GenericAll = FileAllAccess,
        };
        var privileges = new byte[256];
        var privilegesLength = (uint)privileges.Length;
        if (!AccessCheck(securityDescriptor, token, FileGenericRead, in mapping, privileges, ref privilegesLength, out _, out var granted))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        return granted;
    }

    /// <summary>
    /// Whether <paramref name="token"/> may read the file or folder at <paramref name="path"/>; <see langword="false"/>
    /// when it does not exist or its descriptor cannot be read.
    /// </summary>
    public static bool IsGranted(SafeAccessTokenHandle token, string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        byte[]? descriptor;
        try
        {
            descriptor = WindowsFileSystemMetadata.Instance.ReadSecurityDescriptor(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return descriptor is not null && IsGranted(token, descriptor);
    }

    /// <summary>
    /// A <see cref="BackupRequest.ReadGate"/> that lets a backup read only what <paramref name="account"/> may read:
    /// every entry's descriptor (read through <paramref name="fileSystem"/>, at the path the run reads) is checked
    /// with the account's token. An entry on a file system without security descriptors (FAT) is readable by anyone.
    /// A descriptor that cannot be read throws, which the run records as a warning and skips the entry.
    /// </summary>
    /// <param name="fileSystem">Where descriptors are read from (the run's own file system seam).</param>
    /// <param name="account">The account's identification or impersonation token; it must outlive the run.</param>
    public static Func<SourceEntry, RunWarning?> Gate(IFileSystemMetadata fileSystem, WindowsIdentity account)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(account);
        var name = account.Name;
        return entry =>
        {
            var descriptor = fileSystem.ReadSecurityDescriptor(entry.ReadPath);
            return descriptor is null || IsGranted(account.AccessToken, descriptor)
                ? null
                : new RunWarning(
                    entry.Path,
                    entry.IsFolder ? WarningCodes.FolderNotReadable : WarningCodes.FileNotReadable,
                    $"Skipped: {name} may not read this {(entry.IsFolder ? "folder" : "file")}, and a backup holds only what the account it runs for can read.",
                    name);
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GenericMapping
    {
        public uint GenericRead;
        public uint GenericWrite;
        public uint GenericExecute;
        public uint GenericAll;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AccessCheck(
        byte[] securityDescriptor,
        SafeAccessTokenHandle clientToken,
        uint desiredAccess,
        in GenericMapping genericMapping,
        byte[] privilegeSet,
        ref uint privilegeSetLength,
        out uint grantedAccess,
        [MarshalAs(UnmanagedType.Bool)] out bool accessStatus);
}
