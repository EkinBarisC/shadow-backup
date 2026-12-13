using ShadowBackup.Format;
using ShadowBackup.Storage;

namespace ShadowBackup;

/// <summary>What kind of thing a destination folder holds.</summary>
public enum DestinationContentsKind
{
    /// <summary>Nothing: the folder is empty or does not exist yet.</summary>
    EmptyOrMissing,

    /// <summary>A repository.</summary>
    Repository,

    /// <summary>Files that are not a repository.</summary>
    OtherFiles,
}

/// <summary>
/// What a destination folder holds. For a repository: when it was created (its oldest key file), how many snapshots it
/// holds and when the newest was written; otherwise those are <see langword="null"/> and 0.
/// </summary>
public sealed record DestinationInspection(
    DestinationContentsKind Kind,
    DateTimeOffset? RepositoryCreated = null,
    int SnapshotCount = 0,
    DateTimeOffset? LastWritten = null);

/// <summary>
/// Reads what a destination folder (a local or UNC path) holds without a password: the repository marker, the plaintext
/// key files and the snapshot files' names and times. Reads only; it writes, renames and deletes nothing.
/// </summary>
public static class DestinationInspector
{
    // Like adding a repository, only files count: a folder holding empty folders only is empty. Hidden system
    // folders (a drive root's System Volume Information) and folders the reader may not list are skipped.
    private static readonly EnumerationOptions AnyFile = new() { RecurseSubdirectories = true, IgnoreInaccessible = true };

    /// <summary>Reads what <paramref name="folder"/> holds.</summary>
    /// <exception cref="IOException">The folder cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The reader may not list the folder.</exception>
    public static DestinationInspection Inspect(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        if (!Directory.Exists(folder))
        {
            return new DestinationInspection(DestinationContentsKind.EmptyOrMissing);
        }

        if (File.Exists(Path.Join(folder, RepositoryLayout.MarkerName)))
        {
            var snapshots = Objects(folder, RepositoryLayout.SnapshotsPrefix).ToList();
            return new DestinationInspection(
                DestinationContentsKind.Repository,
                RepositoryCreated: Created(folder),
                SnapshotCount: snapshots.Count,
                LastWritten: snapshots.Count == 0
                    ? null
                    : new DateTimeOffset(snapshots.Max(file => file.LastWriteTimeUtc), TimeSpan.Zero));
        }

        return Directory.EnumerateFiles(folder, "*", AnyFile).Any(file => !IsTemporary(file))
            ? new DestinationInspection(DestinationContentsKind.OtherFiles)
            : new DestinationInspection(DestinationContentsKind.EmptyOrMissing);
    }

    /// <summary>The oldest readable key file's creation time; <see langword="null"/> when none can be read.</summary>
    private static DateTimeOffset? Created(string folder)
    {
        DateTimeOffset? oldest = null;
        foreach (var file in Objects(folder, RepositoryLayout.KeysPrefix))
        {
            try
            {
                var created = KeyFile.Parse(file.Name, File.ReadAllBytes(file.FullName)).Created;
                oldest = oldest is null || created < oldest ? created : oldest;
            }
            catch (Exception ex) when (ex is RepositoryException or IOException or UnauthorizedAccessException)
            {
                // A damaged or unreadable key file says nothing about when the repository was made.
            }
        }

        return oldest;
    }

    /// <summary>The objects under <paramref name="prefix"/> (a folder of the layout), skipping the backend's temporary files.</summary>
    private static IEnumerable<FileInfo> Objects(string folder, string prefix)
    {
        var directory = new DirectoryInfo(Path.Join(folder, prefix.TrimEnd('/')));
        return directory.Exists
            ? directory.EnumerateFiles("*", SearchOption.AllDirectories).Where(file => !IsTemporary(file.Name))
            : [];
    }

    private static bool IsTemporary(string path) =>
        path.EndsWith(LocalFileSystemBackend.TempSuffix, StringComparison.Ordinal)
        || path.EndsWith(LocalFileSystemBackend.DeletedSuffix, StringComparison.Ordinal);
}
