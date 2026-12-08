namespace ShadowBackup.Tests;

/// <summary>The comparison helpers must compare what is on disk, or every test built on them checks the wrong thing.</summary>
public sealed class TestDataTests
{
    /// <summary>
    /// Creating a child sets its folder's modified time, but NTFS leaves the copy of the folder's times in the parent's
    /// directory index (what enumeration returns) as it was until something reads the folder itself. The comparison
    /// must use the folder's real times, not that stale copy.
    /// </summary>
    /// <remarks>
    /// The folder's real modified time cannot be known while the copy is still stale: reading it refreshes the copy,
    /// and it is not the child's creation time (NTFS stamps the two separately, a fraction of a millisecond apart).
    /// So the fresh tree first copies exactly what the stale index says, which must not compare equal; that comparison
    /// reads the folder's real times, after which they are known exactly and the trees must compare equal.
    /// </remarks>
    [Fact]
    public void Same_metadata_compares_the_real_times_of_a_folder_whose_child_came_later()
    {
        using var temp = new TempDirectory();
        var stale = temp.Combine("stale");
        var fresh = temp.Combine("fresh");
        var fileTime = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);

        // Well past one clock tick (15.6 ms at most), so the folder's modified time moves away from the indexed copy.
        Directory.CreateDirectory(Path.Combine(stale, "folder"));
        Thread.Sleep(50);
        File.WriteAllBytes(Path.Combine(stale, "folder", "file"), [1]);
        SetTimes(new FileInfo(Path.Combine(stale, "folder", "file")), fileTime, fileTime);

        // Read without touching the folder itself, which would refresh the index entry and hide the problem.
        var indexed = new DirectoryInfo(stale).EnumerateDirectories("folder").Single();

        Directory.CreateDirectory(Path.Combine(fresh, "folder"));
        File.WriteAllBytes(Path.Combine(fresh, "folder", "file"), [1]);
        SetTimes(new FileInfo(Path.Combine(fresh, "folder", "file")), fileTime, fileTime);
        SetTimes(new DirectoryInfo(Path.Combine(fresh, "folder")), indexed.CreationTimeUtc, indexed.LastWriteTimeUtc);
        SetTimes(new DirectoryInfo(fresh), new DirectoryInfo(stale).CreationTimeUtc, new DirectoryInfo(stale).LastWriteTimeUtc);

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => TestData.AssertSameMetadata(stale, fresh));

        new DirectoryInfo(Path.Combine(fresh, "folder")).LastWriteTimeUtc =
            new DirectoryInfo(Path.Combine(stale, "folder")).LastWriteTimeUtc;
        TestData.AssertSameMetadata(stale, fresh);
    }

    private static void SetTimes(FileSystemInfo info, DateTime created, DateTime modified)
    {
        info.CreationTimeUtc = created;
        info.LastWriteTimeUtc = modified;
    }
}
