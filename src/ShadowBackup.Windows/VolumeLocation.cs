using System.Runtime.InteropServices;

namespace ShadowBackup.Windows;

/// <summary>
/// Where a path lives by volume rather than by drive letter: the volume GUID (as in <c>\\?\Volume{GUID}\</c>) and the
/// path below the volume's root. An external disk keeps its volume GUID when it is plugged in again, even if it gets
/// another drive letter, so a destination is recognized by it (drive-connect trigger) and found through it.
/// </summary>
/// <param name="VolumeId">The volume GUID.</param>
/// <param name="PathOnVolume">The path below the volume's root, without a leading separator; empty for the root.</param>
public sealed partial record VolumeLocation(Guid VolumeId, string PathOnVolume)
{
    private const int MaxPath = 32 * 1024;
    private const string VolumePrefix = @"\\?\Volume{";

    /// <summary>
    /// The volume holding <paramref name="path"/> (fully qualified, on a local or external disk) and the path on it;
    /// <see langword="null"/> when it is not on a volume with a GUID (a network share, a subst drive, a missing drive).
    /// </summary>
    public static VolumeLocation? Of(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return null;
        }

        var full = Path.GetFullPath(path);
        var root = new char[MaxPath];
        if (!GetVolumePathNameW(full, root, root.Length))
        {
            return null;
        }

        var mountPoint = new string(root, 0, Array.IndexOf(root, '\0'));
        if (VolumeIdOf(mountPoint) is not { } volume)
        {
            return null;
        }

        var below = full.Length > mountPoint.Length ? full[mountPoint.Length..] : string.Empty;
        return new VolumeLocation(volume, Path.TrimEndingDirectorySeparator(below.TrimStart('\\')));
    }

    /// <summary>
    /// The volume GUID of a volume device interface (the symbolic link a volume arrival notification carries, such as
    /// <c>\\?\STORAGE#Volume#{...}#{53f5630d-b6bf-11d0-94f2-00a0c91efb8b}</c>), or of a mount point such as <c>E:\</c>;
    /// <see langword="null"/> when Windows does not resolve it (yet).
    /// </summary>
    public static Guid? VolumeIdOf(string deviceInterfaceOrMountPoint)
    {
        ArgumentNullException.ThrowIfNull(deviceInterfaceOrMountPoint);
        var name = new char[64];
        var mountPoint = deviceInterfaceOrMountPoint.EndsWith('\\') ? deviceInterfaceOrMountPoint : deviceInterfaceOrMountPoint + '\\';
        if (!GetVolumeNameForVolumeMountPointW(mountPoint, name, name.Length))
        {
            return null;
        }

        var volume = new string(name, 0, Array.IndexOf(name, '\0'));
        return volume.StartsWith(VolumePrefix, StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(volume.AsSpan(VolumePrefix.Length - 1, 38), out var id)
            ? id
            : null;
    }

    /// <summary>
    /// The path as it is reached now: below the volume's current drive letter or mounted folder; <see langword="null"/>
    /// when the volume is not connected or mounted anywhere.
    /// </summary>
    public string? CurrentPath()
    {
        var volume = $@"\\?\Volume{{{VolumeId:D}}}\";
        var names = new char[MaxPath];
        if (!GetVolumePathNamesForVolumeNameW(volume, names, names.Length, out _))
        {
            return null;
        }

        var end = Array.IndexOf(names, '\0');
        if (end <= 0)
        {
            return null;
        }

        var mountPoint = new string(names, 0, end);
        return PathOnVolume.Length == 0 ? mountPoint : Path.Combine(mountPoint, PathOnVolume);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumePathNameW(string fileName, [Out] char[] volumePathName, int bufferLength);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeNameForVolumeMountPointW(string volumeMountPoint, [Out] char[] volumeName, int bufferLength);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNamesForVolumeNameW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumePathNamesForVolumeNameW(string volumeName, [Out] char[] volumePathNames, int bufferLength, out int returnLength);
}
