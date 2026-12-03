using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class SelectiveRestoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Only_the_selected_file_is_restored_at_its_snapshot_path()
    {
        using var temp = new TempDirectory();
        var (repository, snapshotId) = await BackUpDocumentsAsync(temp);

        var result = await repository.RestoreAsync(
            new RestoreRequest(snapshotId, temp.Combine("restored")) { Paths = ["Documents/sub/data.bin"] }, Ct);

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Equal(1, result.Summary.Files);
        Assert.Equal(["Documents"], Names(temp.Combine("restored")));
        Assert.Equal(["sub"], Names(temp.Combine("restored", "Documents")));
        Assert.Equal(TestData.Random(10_000, seed: 1), await File.ReadAllBytesAsync(temp.Combine("restored", "Documents", "sub", "data.bin"), Ct));
    }

    [Fact]
    public async Task Selected_folders_restore_whole_and_overlapping_selections_are_merged()
    {
        using var temp = new TempDirectory();
        var (repository, snapshotId) = await BackUpDocumentsAsync(temp);

        var result = await repository.RestoreAsync(
            new RestoreRequest(snapshotId, temp.Combine("restored")) { Paths = ["documents\\SUB", "Documents/sub/other.txt", "Music/"] }, Ct);

        Assert.Equal(3, result.Summary.Files);
        Assert.Equal(["Documents", "Music"], Names(temp.Combine("restored")));
        Assert.Equal(["data.bin", "other.txt"], Names(temp.Combine("restored", "Documents", "sub")));
        Assert.Equal(["song.mp3"], Names(temp.Combine("restored", "Music")));
    }

    [Theory]
    [InlineData("Documents/missing.txt")]
    [InlineData("Documents/notes.txt/below-a-file")]
    [InlineData("../outside")]
    public async Task A_selected_path_that_is_not_in_the_snapshot_fails_before_anything_is_written(string path)
    {
        using var temp = new TempDirectory();
        var (repository, snapshotId) = await BackUpDocumentsAsync(temp);

        var error = await Assert.ThrowsAsync<RepositoryException>(() => repository.RestoreAsync(
            new RestoreRequest(snapshotId, temp.Combine("restored")) { Paths = ["Music", path] }, Ct));

        Assert.Equal(RepositoryError.PathNotFound, error.Error);
        Assert.False(Directory.Exists(temp.Combine("restored")));
    }

    [Fact]
    public async Task Skip_leaves_existing_files_alone_and_restores_the_rest()
    {
        using var temp = new TempDirectory();
        var (repository, snapshotId) = await BackUpDocumentsAsync(temp);
        var target = await PrepareTargetWithConflictsAsync(temp);

        var result = await repository.RestoreAsync(new RestoreRequest(snapshotId, target) { Conflicts = ConflictPolicy.Skip }, Ct);

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Equal(2, result.Summary.FilesSkipped);
        Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(target, "Documents", "notes.txt"), Ct));
        Assert.Equal(["mine.txt"], Names(Path.Combine(target, "Documents", "sub", "other.txt")));
        Assert.Equal(TestData.Random(10_000, seed: 1), await File.ReadAllBytesAsync(Path.Combine(target, "Documents", "sub", "data.bin"), Ct));
        Assert.Equal(["Documents", "Music"], Names(target));
    }

    [Fact]
    public async Task Overwrite_replaces_existing_files_but_never_a_folder()
    {
        using var temp = new TempDirectory();
        var (repository, snapshotId) = await BackUpDocumentsAsync(temp);
        var target = await PrepareTargetWithConflictsAsync(temp);

        var result = await repository.RestoreAsync(new RestoreRequest(snapshotId, target) { Conflicts = ConflictPolicy.Overwrite }, Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, result.Outcome);
        Assert.Equal(Path.Combine("Documents", "sub", "other.txt"), Assert.Single(result.Warnings).Path);
        Assert.Equal(1, result.Summary.FilesSkipped);
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(target, "Documents", "notes.txt"), Ct));
        Assert.Equal(["mine.txt"], Names(Path.Combine(target, "Documents", "sub", "other.txt")));
        Assert.DoesNotContain(Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories), path => path.EndsWith(".sb-restore", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Keep_both_restores_next_to_existing_entries_under_a_free_name()
    {
        using var temp = new TempDirectory();
        var (repository, snapshotId) = await BackUpDocumentsAsync(temp);
        var target = await PrepareTargetWithConflictsAsync(temp);
        await File.WriteAllTextAsync(Path.Combine(target, "Documents", "notes (1).txt"), "taken", Ct);

        var result = await repository.RestoreAsync(new RestoreRequest(snapshotId, target) { Conflicts = ConflictPolicy.KeepBoth }, Ct);

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Equal(4, result.Summary.Files);
        Assert.Equal(["notes (1).txt", "notes (2).txt", "notes.txt", "sub"], Names(Path.Combine(target, "Documents")));
        Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(target, "Documents", "notes.txt"), Ct));
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(target, "Documents", "notes (2).txt"), Ct));
        Assert.Equal(["data.bin", "other (1).txt", "other.txt"], Names(Path.Combine(target, "Documents", "sub")));
        Assert.Equal("other", await File.ReadAllTextAsync(Path.Combine(target, "Documents", "sub", "other (1).txt"), Ct));
    }

    [Fact]
    public async Task A_file_with_damaged_data_is_reported_by_path_and_every_other_file_is_restored()
    {
        using var temp = new TempDirectory();
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitAsync(backend, "pw", Ct);
        var damaged = temp.Combine("damaged.bin");
        var intact = temp.Combine("intact.txt");
        await File.WriteAllBytesAsync(damaged, TestData.Random(5_000, seed: 12), Ct);
        await File.WriteAllTextAsync(intact, "intact", Ct);
        await repository.BackupAsync(new BackupRequest([damaged]), Ct);
        var firstPacks = await backend.ListAsync("data/", Ct).ToListAsync(Ct);
        var backup = await repository.BackupAsync(new BackupRequest([damaged, intact]), Ct);
        // The first run's largest pack holds damaged.bin's data; the second run's packs hold everything else.
        var packs = new List<(string Name, byte[] Bytes)>();
        foreach (var name in firstPacks)
        {
            packs.Add((name, await backend.GetAsync(name, Ct)));
        }

        var (pack, bytes) = packs.MaxBy(p => p.Bytes.Length);
        bytes[bytes.Length / 2] ^= 0x01; // inside the file data, not the small security descriptor blob before it
        await backend.DeleteAsync(pack, Ct);
        await backend.PutIfAbsentAsync(pack, bytes, Ct);

        var result = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Equal(1, result.Summary.FilesFailed);
        Assert.Equal(1, result.Summary.Files);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal("damaged.bin", warning.Path);
        Assert.Contains("Not restored", warning.Message, StringComparison.Ordinal);
        Assert.Equal(["intact.txt"], Names(temp.Combine("restored")));
    }

    [Fact]
    public async Task Progress_counts_up_to_the_selected_totals()
    {
        using var temp = new TempDirectory();
        var (repository, snapshotId) = await BackUpDocumentsAsync(temp);
        var reports = new RecordingProgress();

        await repository.RestoreAsync(new RestoreRequest(snapshotId, temp.Combine("restored")) { Paths = ["Documents"] }, reports, Ct);

        Assert.All(reports.Items, report => Assert.Equal((3L, 10_010L), (report.FilesTotal, report.BytesTotal)));
        Assert.Equal((0L, 0L), (reports.Items[0].FilesDone, reports.Items[0].BytesDone));
        Assert.Equal((3L, 10_010L), (reports.Items[^1].FilesDone, reports.Items[^1].BytesDone));
        Assert.True(reports.Items.Count > 4, "Progress is reported while large files are written, not only per file.");
        Assert.Contains(reports.Items, report => report.CurrentPath == Path.Combine("Documents", "sub", "data.bin"));
    }

    [Fact]
    public async Task Cancelling_ends_the_restore_as_Cancelled_without_partial_files()
    {
        using var temp = new TempDirectory();
        var (repository, snapshotId) = await BackUpDocumentsAsync(temp);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        // Cancel half way through data.bin (10 000 bytes in ~1 KiB chunks).
        var progress = new RecordingProgress(report =>
        {
            if (report.CurrentPath?.EndsWith("data.bin", StringComparison.Ordinal) == true && report.BytesDone > 4_000)
            {
                cancellation.Cancel();
            }
        });

        var result = await repository.RestoreAsync(new RestoreRequest(snapshotId, temp.Combine("restored")), progress, cancellation.Token);

        Assert.Equal(RunOutcome.Cancelled, result.Outcome);
        Assert.Empty(Directory.EnumerateFiles(temp.Combine("restored", "Documents", "sub")));
        Assert.False(Directory.Exists(temp.Combine("restored", "Music")));
    }

    /// <summary>
    /// A target that already has Documents/notes.txt ("mine") and a folder Documents/sub/other.txt holding mine.txt.
    /// </summary>
    private static async Task<string> PrepareTargetWithConflictsAsync(TempDirectory temp)
    {
        var target = temp.Combine("restored");
        Directory.CreateDirectory(Path.Combine(target, "Documents", "sub", "other.txt"));
        await File.WriteAllTextAsync(Path.Combine(target, "Documents", "notes.txt"), "mine", Ct);
        await File.WriteAllTextAsync(Path.Combine(target, "Documents", "sub", "other.txt", "mine.txt"), "mine", Ct);
        return target;
    }

    private static List<string> Names(string folder) =>
        [.. Directory.EnumerateFileSystemEntries(folder).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

    /// <summary>Documents/notes.txt, Documents/sub/data.bin, Documents/sub/other.txt and Music/song.mp3.</summary>
    private static async Task<(Repository Repository, string SnapshotId)> BackUpDocumentsAsync(TempDirectory temp)
    {
        var documents = temp.Combine("src", "Documents");
        var music = temp.Combine("src", "Music");
        Directory.CreateDirectory(Path.Combine(documents, "sub"));
        Directory.CreateDirectory(music);
        await File.WriteAllTextAsync(Path.Combine(documents, "notes.txt"), "hello", Ct);
        await File.WriteAllBytesAsync(Path.Combine(documents, "sub", "data.bin"), TestData.Random(10_000, seed: 1), Ct);
        await File.WriteAllTextAsync(Path.Combine(documents, "sub", "other.txt"), "other", Ct);
        await File.WriteAllBytesAsync(Path.Combine(music, "song.mp3"), TestData.Random(3_000, seed: 2), Ct);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        var backup = await repository.BackupAsync(new BackupRequest([documents, music]), Ct);
        return (repository, backup.SnapshotId!);
    }

    /// <summary>Records reports synchronously (unlike Progress&lt;T&gt;, which posts them).</summary>
    private sealed class RecordingProgress(Action<RestoreProgress>? onReport = null) : IProgress<RestoreProgress>
    {
        public List<RestoreProgress> Items { get; } = [];

        public void Report(RestoreProgress value)
        {
            Items.Add(value);
            onReport?.Invoke(value);
        }
    }
}
