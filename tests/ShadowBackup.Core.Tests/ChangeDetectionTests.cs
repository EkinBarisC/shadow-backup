using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class ChangeDetectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Backing_up_an_unchanged_folder_again_reads_nothing_and_adds_nothing()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        var first = await repository.BackupAsync(new BackupRequest([source]), Ct);

        var second = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.True(first.Summary.BytesRead > 0);
        Assert.Equal(0, second.Summary.BytesRead);
        Assert.Equal(0, second.Summary.BytesAdded);
        Assert.Equal(first.Summary.Files, second.Summary.Files);
        await repository.RestoreAsync(new RestoreRequest(second.SnapshotId!, temp.Combine("restored")), Ct);
        TestData.AssertSameTree(source, temp.Combine("restored", "source"));
    }

    [Fact]
    public async Task Only_files_that_changed_since_the_parent_are_read()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "sub", "notes.txt"), "edited notes", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "new.txt"), "brand new", Ct);

        var second = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal("edited notes".Length + "brand new".Length, second.Summary.BytesRead);
        await repository.RestoreAsync(new RestoreRequest(second.SnapshotId!, temp.Combine("restored")), Ct);
        TestData.AssertSameTree(source, temp.Combine("restored", "source"));
    }

    [Fact]
    public async Task A_file_rewritten_with_the_same_size_and_timestamp_is_still_read_because_its_change_time_moved()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var file = Path.Combine(source, "sub", "notes.txt");
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);
        var mtime = File.GetLastWriteTimeUtc(file);
        await File.WriteAllTextAsync(file, "NOTES", Ct);
        File.SetLastWriteTimeUtc(file, mtime);

        var second = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal(5, second.Summary.BytesRead);
        await repository.RestoreAsync(new RestoreRequest(second.SnapshotId!, temp.Combine("restored")), Ct);
        Assert.Equal("NOTES", await File.ReadAllTextAsync(temp.Combine("restored", "source", "sub", "notes.txt"), Ct));
    }

    [Fact]
    public async Task Force_reread_ignores_the_parent_and_reads_every_file()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        var first = await repository.BackupAsync(new BackupRequest([source]), Ct);

        var second = await repository.BackupAsync(new BackupRequest([source]) { ForceReread = true }, Ct);

        Assert.Equal(first.Summary.BytesRead, second.Summary.BytesRead);
        Assert.Equal(0, second.Summary.BytesAdded);
    }

    [Fact]
    public async Task A_backup_of_different_sources_does_not_use_another_snapshot_as_its_parent()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var other = temp.Combine("other");
        Directory.CreateDirectory(other);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);
        var first = await repository.BackupAsync(new BackupRequest([other, source]), Ct);

        var second = await repository.BackupAsync(new BackupRequest([other, source]), Ct);

        Assert.True(first.Summary.BytesRead > 0);
        Assert.Equal(0, second.Summary.BytesRead);
    }

    [Fact]
    public async Task A_snapshot_records_its_parent_and_the_first_one_has_none()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        var first = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var second = await repository.BackupAsync(new BackupRequest([source]) { ForceReread = true }, Ct);
        var snapshots = new Snapshots.SnapshotStore(repository.Backend, repository.Keys);

        Assert.Null((await snapshots.ReadAsync(first.SnapshotId!, Ct)).Parent);
        Assert.Equal(first.SnapshotId!, (await snapshots.ReadAsync(second.SnapshotId!, Ct)).Parent);
    }

    [Fact]
    public async Task The_parent_of_a_plan_backup_is_the_latest_snapshot_of_that_plan()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var plan = new SnapshotPlan(Guid.NewGuid(), "Documents");
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        var manual = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var first = await repository.BackupAsync(new BackupRequest([source]) { Plan = plan }, Ct);
        var second = await repository.BackupAsync(new BackupRequest([source]) { Plan = plan }, Ct);
        var snapshots = new Snapshots.SnapshotStore(repository.Backend, repository.Keys);

        Assert.True(first.Summary.BytesRead > 0, "A plan's first backup has no parent, even if a manual one of the same folder exists.");
        Assert.Equal(0, second.Summary.BytesRead);
        Assert.Equal(first.SnapshotId!, (await snapshots.ReadAsync(second.SnapshotId!, Ct)).Parent);
        Assert.NotEqual(manual.SnapshotId!, (await snapshots.ReadAsync(first.SnapshotId!, Ct)).Parent);
    }

    [Fact]
    public async Task A_damaged_parent_tree_is_a_warning_and_its_files_are_read_again()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        var first = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await DamageEveryTreeAsync(repository, backend);

        var second = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, second.Outcome);
        Assert.Contains(second.Warnings, w => w.Message.Contains("Parent snapshot", StringComparison.Ordinal));
        Assert.Equal(first.Summary.BytesRead, second.Summary.BytesRead);
    }

    /// <summary>Flips a byte in the middle of every tree blob, so the Parent snapshot's trees fail authentication.</summary>
    private static async Task DamageEveryTreeAsync(Repository repository, InMemoryStorageBackend backend)
    {
        using var compressor = new Compression.ZstdCompressor(3);
        var index = await Packs.RepositoryIndex.LoadAsync(repository.Backend, repository.Keys, compressor, Ct);
        foreach (var (packId, blobs) in index.Packs)
        {
            var name = Format.RepositoryLayout.PackName(packId);
            var bytes = await backend.GetAsync(name, Ct);
            foreach (var blob in blobs.Where(blob => blob.Type == Format.BlobType.Tree))
            {
                bytes[blob.Offset + (blob.Length / 2)] ^= 0x40;
            }

            await backend.DeleteAsync(name, Ct);
            await backend.PutIfAbsentAsync(name, bytes, Ct);
        }
    }

    internal static async Task<string> CreateSourceAsync(TempDirectory temp)
    {
        var source = temp.Combine("source");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        await File.WriteAllBytesAsync(Path.Combine(source, "big.bin"), TestData.Random(20_000, seed: 7), Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "sub", "notes.txt"), "notes", Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "sub", "empty.bin"), [], Ct);
        return source;
    }
}
