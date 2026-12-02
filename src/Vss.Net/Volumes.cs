using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Vss.Net;

/// <summary>Resolves a path to the volume it lives on (mount points included) through kernel32.</summary>
internal static partial class Volumes
{
    private const int MaxPath = 32_768;

    /// <summary>The folder where the volume holding <paramref name="fullPath"/> is mounted, such as <c>C:\</c>; it ends with a backslash.</summary>
    public static string MountPointOf(string fullPath)
    {
        var buffer = new char[MaxPath];
        if (!GetVolumePathNameW(fullPath, buffer, (uint)buffer.Length))
        {
            throw new IOException($"Cannot find the volume of '{fullPath}'.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        return Terminate(buffer);
    }

    /// <summary>The volume GUID path (<c>\\?\Volume{…}\</c>) of a mount point.</summary>
    public static string VolumeNameOf(string mountPoint)
    {
        var buffer = new char[64];
        if (!GetVolumeNameForVolumeMountPointW(mountPoint, buffer, (uint)buffer.Length))
        {
            throw new IOException($"'{mountPoint}' is not a mounted local volume.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        return Terminate(buffer);
    }

    private static string Terminate(char[] buffer)
    {
        var text = new string(buffer, 0, Array.IndexOf(buffer, '\0') is var end and >= 0 ? end : buffer.Length);
        return text.EndsWith('\\') ? text : text + '\\';
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumePathNameW(string fileName, [Out] char[] volumePathName, uint bufferLength);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeNameForVolumeMountPointW(string volumeMountPoint, [Out] char[] volumeName, uint bufferLength);
}
