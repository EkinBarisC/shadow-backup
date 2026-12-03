using Microsoft.Win32;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>The fixed and removable drives that are ready, for the setup wizard's destinations.</summary>
internal sealed class WindowsVolumes : IVolumes
{
    public IReadOnlyList<Volume> Connected()
    {
        var system = Path.GetPathRoot(Environment.SystemDirectory) ?? string.Empty;
        var volumes = new List<Volume>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady)
                {
                    continue;
                }

                volumes.Add(new Volume(
                    drive.RootDirectory.FullName,
                    drive.VolumeLabel,
                    drive.DriveType == DriveType.Removable,
                    string.Equals(drive.Name, system, StringComparison.OrdinalIgnoreCase),
                    drive.AvailableFreeSpace,
                    drive.TotalSize));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A drive that went away or can't be read is not offered.
            }
        }

        return volumes;
    }
}

/// <summary>
/// The user's known folders, where Windows says they are (redirected to OneDrive or elsewhere), each marked when
/// OneDrive syncs it.
/// </summary>
internal sealed class WindowsKnownFolders : IKnownFolders
{
    // FOLDERID_Downloads, which Environment.SpecialFolder does not name.
    private const string DownloadsId = "{374DE290-123F-4565-9164-39C4925E467B}";
    private const string ShellFoldersKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";

    // Where OneDrive (personal, work or school) keeps its folder.
    private static readonly string[] OneDriveVariables = ["OneDrive", "OneDriveConsumer", "OneDriveCommercial"];

    private static readonly Environment.SpecialFolder[] Folders =
    [
        Environment.SpecialFolder.MyDocuments,
        Environment.SpecialFolder.Desktop,
        Environment.SpecialFolder.MyPictures,
        Environment.SpecialFolder.MyVideos,
        Environment.SpecialFolder.MyMusic,
    ];

    public IReadOnlyList<KnownFolder> Suggested()
    {
        var oneDrives = OneDriveVariables
            .Select(Environment.GetEnvironmentVariable)
            .OfType<string>()
            .Where(path => path.Length > 0)
            .Select(Path.TrimEndingDirectorySeparator)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var paths = Folders
            .Select(folder => Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify))
            .Append(Downloads())
            .Where(path => path.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return [.. paths.Select(path => new KnownFolder(path, oneDrives.Any(root => IsUnder(path, root))))];
    }

    private static string Downloads()
    {
        using var key = Registry.CurrentUser.OpenSubKey(ShellFoldersKey);
        return key?.GetValue(DownloadsId) is string path
            ? Environment.ExpandEnvironmentVariables(path)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), nameof(Downloads));
    }

    private static bool IsUnder(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
