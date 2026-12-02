using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class BackupRestoreFailureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_snapshot_can_be_restored_by_a_unique_prefix_of_its_id()
    {
        using var temp = new TempDirectory();
        var (repository, backup) = await BackUpOneFileAsync(temp);

        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId![..8], temp.Combine("restored")), Ct);

        Assert.Equal(backup.SnapshotId, restore.SnapshotId);
        Assert.Equal(1, restore.Summary.Files);
        Assert.Equal("content", await File.ReadAllTextAsync(temp.Combine("restored", "file.txt"), Ct));
    }

    [Fact]
    public async Task Restoring_an_unknown_snapshot_fails_with_SnapshotNotFound()
    {
        using var temp = new TempDirectory();
        var (repository, _) = await BackUpOneFileAsync(temp);

        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => repository.RestoreAsync(new RestoreRequest("0000000000", temp.Combine("restored")), Ct));

        Assert.Equal(RepositoryError.SnapshotNotFound, error.Error);
        Assert.False(Directory.Exists(temp.Combine("restored")));
    }

    [Fact]
    public async Task Restore_refuses_a_target_folder_that_is_not_empty_and_leaves_it_untouched()
    {
        using var temp = new TempDirectory();
        var (repository, backup) = await BackUpOneFileAsync(temp);
        Directory.CreateDirectory(temp.Combine("restored"));
        await File.WriteAllTextAsync(temp.Combine("restored", "file.txt"), "mine", Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct));

        Assert.Equal(RepositoryError.TargetNotEmpty, error.Error);
        Assert.Equal("mine", await File.ReadAllTextAsync(temp.Combine("restored", "file.txt"), Ct));
    }

    [Fact]
    public async Task A_missing_source_fails_before_anything_is_written()
    {
        using var temp = new TempDirectory();
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitAsync(backend, "pw", Ct);
        var before = await backend.ListAsync("", Ct).ToListAsync(Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => repository.BackupAsync(new BackupRequest([temp.Combine("no such folder")]), Ct));

        Assert.Equal(RepositoryError.InvalidSource, error.Error);
        Assert.Equal(before, await backend.ListAsync("", Ct).ToListAsync(Ct));
    }

    [Fact]
    public async Task Two_sources_with_the_same_name_are_refused()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine("a", "docs"));
        Directory.CreateDirectory(temp.Combine("b", "Docs"));
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => repository.BackupAsync(new BackupRequest([temp.Combine("a", "docs"), temp.Combine("b", "Docs")]), Ct));

        Assert.Equal(RepositoryError.InvalidSource, error.Error);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_becomes_a_warning_and_the_rest_is_backed_up()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("source");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "readable.txt"), "fine", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "locked.txt"), "locked", Ct);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        BackupResult backup;
        using (new FileStream(Path.Combine(source, "locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        }

        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);
        Assert.Equal(RunOutcome.CompletedWithWarnings, backup.Outcome);
        var warning = Assert.Single(backup.Warnings);
        Assert.EndsWith("locked.txt", warning.Path, StringComparison.Ordinal);
        Assert.Equal(1, backup.Summary.Warnings);
        Assert.Equal(["readable.txt"], Directory.GetFiles(temp.Combine("restored", "source")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Restore_fails_loudly_naming_the_file_whose_data_was_tampered_with_and_writes_none_of_it()
    {
        using var temp = new TempDirectory();
        var backend = new InMemoryStorageBackend();
        var source = temp.Combine("report.bin");
        await File.WriteAllBytesAsync(source, TestData.Random(5_000, seed: 12), Ct);
        var repository = await TestRepository.InitAsync(backend, "pw", Ct);
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        // The file's data pack is the largest; the tree packs stay intact so restore reaches the file.
        var packs = new List<(string Name, byte[] Bytes)>();
        foreach (var name in await backend.ListAsync("data/", Ct).ToListAsync(Ct))
        {
            packs.Add((name, await backend.GetAsync(name, Ct)));
        }

        var (pack, bytes) = packs.MaxBy(p => p.Bytes.Length);
        bytes[bytes.Length / 2] ^= 0x01; // inside the file data, not the small security descriptor blob before it
        await backend.DeleteAsync(pack, Ct);
        await backend.PutIfAbsentAsync(pack, bytes, Ct);

        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.Failed, restore.Outcome);
        Assert.Equal(1, restore.Summary.FilesFailed);
        Assert.Equal("report.bin", Assert.Single(restore.Warnings).Path);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Combine("restored")));
    }

    private static async Task<(Repository Repository, BackupResult Backup)> BackUpOneFileAsync(TempDirectory temp)
    {
        var file = temp.Combine("file.txt");
        await File.WriteAllTextAsync(file, "content", Ct);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        return (repository, await repository.BackupAsync(new BackupRequest([file]), Ct));
    }
}
