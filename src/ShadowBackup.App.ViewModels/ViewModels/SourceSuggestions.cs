using ShadowBackup.App.Shell;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// The folders the app suggests backing up: the user's known folders that exist and hold data. The setup wizard offers
/// them as sources; Plans offers each as a starting point. Both touch the disk, so call them off the UI thread.
/// </summary>
internal static class SourceSuggestions
{
    /// <summary>The known folders that exist and are not empty, in the order Windows lists them.</summary>
    public static IReadOnlyList<KnownFolder> Of(IKnownFolders knownFolders) =>
        [.. knownFolders.Suggested().Where(folder => HoldsData(folder.Path))];

    /// <summary>The bytes of the files under <paramref name="path"/> that can be read; links are not followed.</summary>
    public static long SizeOf(string path)
    {
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            return new DirectoryInfo(path).EnumerateFiles("*", options).Sum(file => file.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>A folder's name for a title (<c>Documents</c>); the path itself for a drive root.</summary>
    public static string TitleOf(string path) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    private static bool HoldsData(string path)
    {
        try
        {
            return Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
