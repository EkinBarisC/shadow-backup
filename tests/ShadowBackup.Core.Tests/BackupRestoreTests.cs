using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class BackupRestoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_backed_up_folder_restores_byte_for_byte()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        await File.WriteAllTextAsync(Path.Combine(source, "notes.txt"), "hello", Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "sub", "data.bin"), TestData.Random(10_000, seed: 1), Ct);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);

        TestData.AssertSameTree(source, temp.Combine("restored", "Documents"));
    }

    [Fact]
    public async Task A_file_larger_than_the_maximum_chunk_restores_with_the_default_parameters()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("big.bin");
        await File.WriteAllBytesAsync(source, TestData.Random(12 * 1024 * 1024, seed: 2), Ct);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);

        Assert.Equal(12 * 1024 * 1024, backup.Summary.BytesRead);
        Assert.Equal(1, backup.Summary.Files);
        Assert.True(File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(temp.Combine("restored", "big.bin"))));
    }

    [Fact]
    public async Task Several_sources_with_empty_files_and_folders_restore_side_by_side()
    {
        using var temp = new TempDirectory();
        var photos = temp.Combine("src", "Photos");
        var music = temp.Combine("other", "Music");
        Directory.CreateDirectory(Path.Combine(photos, "empty folder"));
        Directory.CreateDirectory(music);
        await File.WriteAllBytesAsync(Path.Combine(photos, "empty.txt"), [], Ct);
        await File.WriteAllBytesAsync(Path.Combine(photos, "a.jpg"), TestData.Random(9_000, seed: 3), Ct);
        await File.WriteAllBytesAsync(Path.Combine(music, "song.mp3"), TestData.Random(20_000, seed: 4), Ct);
        var single = temp.Combine("single.txt");
        await File.WriteAllTextAsync(single, "just a file", Ct);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([photos, music, single]), Ct);
        var restored = temp.Combine("restored");
        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, restored), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Equal(4, backup.Summary.Files);
        Assert.Equal(3, backup.Summary.Dirs);
        TestData.AssertSameTree(photos, Path.Combine(restored, "Photos"));
        TestData.AssertSameTree(music, Path.Combine(restored, "Music"));
        Assert.Equal("just a file", await File.ReadAllTextAsync(Path.Combine(restored, "single.txt"), Ct));
    }

    [Fact]
    public async Task Backing_up_unchanged_content_again_adds_nothing()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(Path.Combine(source, "a.bin"), TestData.Random(50_000, seed: 5), Ct);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        var first = await repository.BackupAsync(new BackupRequest([source]), Ct);

        var second = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.True(first.Summary.BytesAdded > 50_000);
        Assert.Equal(0, second.Summary.BytesAdded);
        Assert.NotEqual(first.SnapshotId, second.SnapshotId);
    }

    [Fact]
    public async Task Duplicate_content_at_different_paths_is_stored_once()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "copy"));
        var content = TestData.Random(100_000, seed: 6);
        await File.WriteAllBytesAsync(Path.Combine(source, "original.bin"), content, Ct);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        var once = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "copy", "duplicate.bin"), content, Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "copy", "another.bin"), content, Ct);

        var twice = await repository.BackupAsync(new BackupRequest([source]), Ct);

        // original.bin is unchanged since the parent and is not read again; the two copies are.
        Assert.Equal(200_000, twice.Summary.BytesRead);
        // Only the changed trees are new; with real 1 MiB chunks their share is far smaller still.
        Assert.True(twice.Summary.BytesAdded < once.Summary.BytesAdded / 8, $"Added {twice.Summary.BytesAdded} of {once.Summary.BytesAdded} bytes for duplicated content.");
    }

    [Fact]
    public async Task A_small_edit_inside_a_large_file_stores_only_the_changed_region()
    {
        using var temp = new TempDirectory();
        var file = temp.Combine("database.bin");
        var content = TestData.Random(200_000, seed: 7);
        await File.WriteAllBytesAsync(file, content, Ct);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        var original = await repository.BackupAsync(new BackupRequest([file]), Ct);
        content.AsSpan(100_000, 10).Fill(0xAB);
        await File.WriteAllBytesAsync(file, content, Ct);

        var edited = await repository.BackupAsync(new BackupRequest([file]), Ct);
        await repository.RestoreAsync(new RestoreRequest(edited.SnapshotId!, temp.Combine("restored")), Ct);

        // The changed chunk plus the file's new tree; chunk boundaries vary with each repository's gear seed.
        Assert.True(edited.Summary.BytesAdded < original.Summary.BytesAdded / 8, $"Added {edited.Summary.BytesAdded} of {original.Summary.BytesAdded} bytes for a 10-byte edit.");
        Assert.Equal(content, await File.ReadAllBytesAsync(temp.Combine("restored", "database.bin"), Ct));
    }

    [Fact]
    public async Task Compressible_data_is_stored_smaller_and_incompressible_data_is_stored_as_is()
    {
        using var temp = new TempDirectory();
        var text = temp.Combine("text.txt");
        var random = temp.Combine("random.bin");
        await File.WriteAllTextAsync(text, string.Concat(Enumerable.Repeat("all work and no play ", 10_000)), Ct);
        await File.WriteAllBytesAsync(random, TestData.Random(200_000, seed: 8), Ct);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var compressible = await repository.BackupAsync(new BackupRequest([text]), Ct);
        var incompressible = await repository.BackupAsync(new BackupRequest([random]), Ct);
        await repository.RestoreAsync(new RestoreRequest(compressible.SnapshotId!, temp.Combine("r1")), Ct);
        await repository.RestoreAsync(new RestoreRequest(incompressible.SnapshotId!, temp.Combine("r2")), Ct);

        Assert.True(compressible.Summary.BytesAdded < compressible.Summary.BytesRead / 10);
        Assert.InRange(incompressible.Summary.BytesAdded, 200_000, 202_000);
        Assert.Equal(await File.ReadAllBytesAsync(text, Ct), await File.ReadAllBytesAsync(temp.Combine("r1", "text.txt"), Ct));
        Assert.Equal(await File.ReadAllBytesAsync(random, Ct), await File.ReadAllBytesAsync(temp.Combine("r2", "random.bin"), Ct));
    }
}
