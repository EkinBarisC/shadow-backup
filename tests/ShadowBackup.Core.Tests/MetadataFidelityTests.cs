using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>Restored files look exactly like the originals (ADR 0014): timestamps, attributes and links.</summary>
public sealed class MetadataFidelityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Timestamps_and_attributes_of_files_and_folders_are_restored()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        var folder = Path.Combine(source, "old folder");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "report.txt");
        var hidden = Path.Combine(source, "hidden.txt");
        await File.WriteAllTextAsync(file, "quarterly", Ct);
        await File.WriteAllTextAsync(hidden, "secret", Ct);
        File.SetCreationTimeUtc(file, new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddTicks(1234567));
        File.SetLastWriteTimeUtc(file, new DateTime(2010, 6, 7, 8, 9, 10, DateTimeKind.Utc).AddTicks(7654321));
        File.SetAttributes(file, FileAttributes.ReadOnly);
        File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.Archive);
        Directory.SetCreationTimeUtc(folder, new DateTime(1999, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Directory.SetLastWriteTimeUtc(folder, new DateTime(2005, 5, 5, 5, 5, 5, DateTimeKind.Utc));
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var restored = temp.Combine("restored");
        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, restored), Ct);

        TestData.AssertSameTree(source, Path.Combine(restored, "Documents"));
        TestData.AssertSameMetadata(source, Path.Combine(restored, "Documents"));
        Assert.Equal(FileAttributes.ReadOnly, File.GetAttributes(Path.Combine(restored, "Documents", "old folder", "report.txt")));
    }

    [Fact]
    public async Task Symlinks_are_stored_as_links_never_followed_and_recreated_on_restore()
    {
        using var temp = new TempDirectory();
        TestData.SkipUnlessSymlinksAreSupported(temp.Path);
        var outside = temp.Combine("outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "big.bin"), "must not be backed up", Ct);
        var source = temp.Combine("Work");
        Directory.CreateDirectory(Path.Combine(source, "v2", "build"));
        await File.WriteAllTextAsync(Path.Combine(source, "v2", "notes.txt"), "notes", Ct);
        File.CreateSymbolicLink(Path.Combine(source, "notes-link.txt"), @"v2\notes.txt");
        Directory.CreateSymbolicLink(Path.Combine(source, "latest"), @"v2\build");
        Directory.CreateSymbolicLink(Path.Combine(source, "escape"), outside);
        File.CreateSymbolicLink(Path.Combine(source, "dangling"), @"C:\does\not\exist.txt");
        Directory.CreateSymbolicLink(Path.Combine(source, "v2", "loop"), source);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var restored = temp.Combine("restored");
        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, restored), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
        Assert.Equal(1, backup.Summary.Files);
        var work = Path.Combine(restored, "Work");
        Assert.Equal(@"v2\notes.txt", new FileInfo(Path.Combine(work, "notes-link.txt")).LinkTarget);
        Assert.Equal("notes", await File.ReadAllTextAsync(Path.Combine(work, "notes-link.txt"), Ct));
        Assert.Equal(@"v2\build", new DirectoryInfo(Path.Combine(work, "latest")).LinkTarget);
        Assert.Equal(outside, new DirectoryInfo(Path.Combine(work, "escape")).LinkTarget);
        Assert.Equal(@"C:\does\not\exist.txt", new FileInfo(Path.Combine(work, "dangling")).LinkTarget);
        Assert.Equal(source, new DirectoryInfo(Path.Combine(work, "v2", "loop")).LinkTarget);
        TestData.AssertSameMetadata(source, work);
    }

    [Fact]
    public async Task A_file_replaced_by_a_link_after_the_parent_snapshot_is_stored_as_the_link()
    {
        using var temp = new TempDirectory();
        var outside = temp.Combine("Archive");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "old.bin"), "outside", Ct);
        var source = temp.Combine("Work");
        Directory.CreateDirectory(Path.Combine(source, "Old"));
        await File.WriteAllTextAsync(Path.Combine(source, "Old", "old.bin"), "inside", Ct);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);
        Directory.Delete(Path.Combine(source, "Old"), recursive: true);
        TestData.CreateJunction(Path.Combine(source, "Old"), outside);

        var second = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var restored = temp.Combine("restored");
        await repository.RestoreAsync(new RestoreRequest(second.SnapshotId!, restored), Ct);

        Assert.Equal(0, second.Summary.Files);
        Assert.True(TestData.IsJunction(Path.Combine(restored, "Work", "Old")), "The folder from the parent snapshot was carried over.");
        Assert.Equal(outside, new DirectoryInfo(Path.Combine(restored, "Work", "Old")).LinkTarget);
    }

    [Fact]
    public async Task Junctions_are_stored_as_junctions_never_followed_and_recreated_on_restore()
    {
        using var temp = new TempDirectory();
        var outside = temp.Combine("Archive");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "old.bin"), "must not be backed up", Ct);
        var source = temp.Combine("Work");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "a", Ct);
        TestData.CreateJunction(Path.Combine(source, "Old"), outside);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var restored = temp.Combine("restored");
        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, restored), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Equal(1, backup.Summary.Files);
        var junction = new DirectoryInfo(Path.Combine(restored, "Work", "Old"));
        Assert.Equal(outside, junction.LinkTarget);
        Assert.True(TestData.IsJunction(junction.FullName), "Restored link is not a junction.");
        Assert.Equal("must not be backed up", await File.ReadAllTextAsync(Path.Combine(junction.FullName, "old.bin"), Ct));
        TestData.AssertSameMetadata(source, Path.Combine(restored, "Work"));
    }
}
