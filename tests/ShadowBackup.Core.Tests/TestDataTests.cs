namespace ShadowBackup.Tests;

/// <summary>The comparison helpers must compare what is on disk, or every test built on them checks the wrong thing.</summary>
public sealed class TestDataTests
{
    /// <summary>
    /// Creating a child sets its folder's modified time to the child's creation time, but NTFS leaves the copy of the
    /// folder's times in the parent's directory index (what enumeration returns) as it was until something reads the
    /// folder itself. A folder whose real times match must compare equal however stale that copy is.
    /// </summary>
    [Fact]
    public void Same_metadata_compares_the_real_times_of_a_folder_whose_child_came_later()
    {
        using var temp = new TempDirectory();
        var stale = temp.Combine("stale");
        var fresh = temp.Combine("fresh");
        var fileTime = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);

        // Well past one clock tick (15.6 ms at most), so the folder's modified time moves away from its creation time.
        Directory.CreateDirectory(Path.Combine(stale, "folder"));
        Thread.Sleep(50);
        File.WriteAllBytes(Path.Combine(stale, "folder", "file"), [1]);

        // Read without touching the folder itself, which would refresh the index entry and hide the problem.
        var child = new FileInfo(Path.Combine(stale, "folder", "file"));
        var folder = new DirectoryInfo(stale).EnumerateDirectories("folder").Single();
        var folderCreated = folder.CreationTimeUtc;
        var folderModified = child.CreationTimeUtc;
        Assert.NotEqual(folderCreated, folderModified);
        SetTimes(child, fileTime, fileTime);

        Directory.CreateDirectory(Path.Combine(fresh, "folder"));
        File.WriteAllBytes(Path.Combine(fresh, "folder", "file"), [1]);
        SetTimes(new FileInfo(Path.Combine(fresh, "folder", "file")), fileTime, fileTime);
        SetTimes(new DirectoryInfo(Path.Combine(fresh, "folder")), folderCreated, folderModified);
        SetTimes(new DirectoryInfo(fresh), new DirectoryInfo(stale).CreationTimeUtc, new DirectoryInfo(stale).LastWriteTimeUtc);

        TestData.AssertSameMetadata(stale, fresh);
    }

    private static void SetTimes(FileSystemInfo info, DateTime created, DateTime modified)
    {
        info.CreationTimeUtc = created;
        info.LastWriteTimeUtc = modified;
    }
}
