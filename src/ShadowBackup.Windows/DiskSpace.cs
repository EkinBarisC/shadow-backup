using System.Runtime.InteropServices;

namespace ShadowBackup.Windows;

/// <summary>The free and total space of the disk or share a folder is on (<c>GetDiskFreeSpaceEx</c>).</summary>
/// <param name="FreeBytes">The free space this process may use (quotas count).</param>
/// <param name="TotalBytes">The size of the disk or share as this process sees it.</param>
public sealed partial record DiskSpace(long FreeBytes, long TotalBytes)
{
    /// <summary>
    /// The space of the disk or share holding <paramref name="path"/>, a local path or a UNC path (reached as this
    /// process); <see langword="null"/> when it cannot be read (a missing drive, an unreachable share).
    /// </summary>
    public static DiskSpace? Of(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        // The folder itself may not exist yet; its disk does.
        var folder = Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar;
        return GetDiskFreeSpaceExW(folder, out var free, out var total, out _)
            ? new DiskSpace((long)free, (long)total)
            : null;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceExW(string directoryName, out ulong freeBytesAvailable, out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);
}
