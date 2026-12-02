using System.Runtime.InteropServices;

using ShadowBackup.Windows;

namespace ShadowBackup.Windows.Tests;

/// <summary>
/// A destination is recognized by its volume GUID, not its drive letter: the GUID of a path's volume, the path found
/// again through the volume's current mount point, and the GUID a volume arrival notification resolves to.
/// </summary>
public sealed partial class VolumeLocationTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void A_folder_is_located_by_its_volume_GUID_and_found_again_through_the_volume()
    {
        var folder = _temp.Combine("repo");
        Directory.CreateDirectory(folder);

        var location = VolumeLocation.Of(folder);

        Assert.NotNull(location);
        Assert.Equal(VolumeLocation.VolumeIdOf(Path.GetPathRoot(folder)!), location.VolumeId);
        Assert.Equal(folder[3..], location.PathOnVolume);
        Assert.Equal(folder, location.CurrentPath(), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_root_of_a_volume_is_an_empty_path_on_it()
    {
        var root = Path.GetPathRoot(_temp.Path)!;

        var location = VolumeLocation.Of(root);

        Assert.NotNull(location);
        Assert.Equal(string.Empty, location.PathOnVolume);
        Assert.Equal(root, location.CurrentPath(), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_path_given_by_its_volume_GUID_is_found_under_the_drive_letter()
    {
        var folder = _temp.Combine("repo");
        Directory.CreateDirectory(folder);
        var volume = VolumeLocation.VolumeIdOf(Path.GetPathRoot(folder)!)!.Value;

        var location = VolumeLocation.Of($@"\\?\Volume{{{volume:D}}}\{folder[3..]}");

        Assert.Equal(new VolumeLocation(volume, folder[3..]), location);
        Assert.Equal(folder, location!.CurrentPath(), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_share_or_a_volume_that_is_not_connected_has_no_location()
    {
        Assert.Null(VolumeLocation.Of(@"\\localhost\C$\Backups"));
        Assert.Null(VolumeLocation.VolumeIdOf(@"\\?\STORAGE#Volume#{00000000-0000-0000-0000-000000000000}#{53f5630d-b6bf-11d0-94f2-00a0c91efb8b}"));
        Assert.Null(new VolumeLocation(Guid.NewGuid(), "Backups").CurrentPath());
    }

    [Fact]
    public void A_volume_device_interface_resolves_to_its_volume_GUID()
    {
        // The symbolic links a volume arrival notification carries: one of them is the system drive's volume.
        var system = VolumeLocation.VolumeIdOf(Path.GetPathRoot(Environment.SystemDirectory)!);

        var resolved = VolumeInterfaces().Select(VolumeLocation.VolumeIdOf).ToList();

        Assert.NotNull(system);
        Assert.Contains(system, resolved);
    }

    private static List<string> VolumeInterfaces()
    {
        var volumeClass = new Guid("53F5630D-B6BF-11D0-94F2-00A0C91EFB8B");
        Assert.Equal(0u, CM_Get_Device_Interface_List_SizeW(out var length, in volumeClass, IntPtr.Zero, 0));
        var buffer = new char[length];
        Assert.Equal(0u, CM_Get_Device_Interface_ListW(in volumeClass, IntPtr.Zero, buffer, length, 0));
        return [.. new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries)];
    }

    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Get_Device_Interface_List_SizeW(out int length, in Guid interfaceClass, IntPtr deviceId, uint flags);

    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Get_Device_Interface_ListW(in Guid interfaceClass, IntPtr deviceId, [Out] char[] buffer, int length, uint flags);
}
