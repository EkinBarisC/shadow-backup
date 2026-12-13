using System.Runtime.CompilerServices;

using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>Warnings, progress and cancellation of a backup Run.</summary>
public sealed class BackupRunControlTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_locked_file_that_is_unchanged_since_the_parent_is_kept_without_reading_it()
    {
        using var temp = new TempDirectory();
        var source = await ChangeDetectionTests.CreateSourceAsync(temp);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);

        BackupResult second;
        using (new FileStream(Path.Combine(source, "big.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            second = await repository.BackupAsync(new BackupRequest([source]), Ct);
        }

        Assert.Equal(RunOutcome.Succeeded, second.Outcome);
        await repository.RestoreAsync(new RestoreRequest(second.SnapshotId!, temp.Combine("restored")), Ct);
        TestData.AssertSameTree(source, temp.Combine("restored", "source"));
    }

    [Fact]
    public async Task A_locked_file_that_must_be_read_is_a_warning_even_with_force_reread()
    {
        using var temp = new TempDirectory();
        var source = await ChangeDetectionTests.CreateSourceAsync(temp);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);

        BackupResult second;
        using (new FileStream(Path.Combine(source, "big.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            second = await repository.BackupAsync(new BackupRequest([source]) { ForceReread = true }, Ct);
        }

        Assert.Equal(RunOutcome.CompletedWithWarnings, second.Outcome);
        Assert.EndsWith("big.bin", Assert.Single(second.Warnings).Path, StringComparison.Ordinal);
        Assert.Equal(1, second.Summary.Warnings);
    }

    [Fact]
    public async Task Progress_is_reported_while_the_backup_runs_and_ends_at_the_summary_counts()
    {
        using var temp = new TempDirectory();
        var source = await ChangeDetectionTests.CreateSourceAsync(temp);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        var reports = new List<BackupProgress>();

        var backup = await repository.BackupAsync(new BackupRequest([source]), new SyncProgress<BackupProgress>(reports.Add), Ct);

        Assert.True(reports.Count > 3);
        Assert.Equal(reports.OrderBy(r => r.BytesRead).ThenBy(r => r.Files), reports);
        var last = reports[^1];
        Assert.Equal((backup.Summary.Files, backup.Summary.Dirs, backup.Summary.BytesRead), (last.Files, last.Dirs, last.BytesRead));

        var reused = new List<BackupProgress>();
        await repository.BackupAsync(new BackupRequest([source]), new SyncProgress<BackupProgress>(reused.Add), Ct);
        Assert.Equal(backup.Summary.BytesRead, reused[^1].BytesReused);
        Assert.Equal(0, reused[^1].BytesRead);
    }

    [Fact]
    public async Task Progress_ends_at_the_counted_totals_which_match_the_summary()
    {
        using var temp = new TempDirectory();
        var source = await ChangeDetectionTests.CreateSourceAsync(temp);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        var reports = new List<BackupProgress>();

        var backup = await repository.BackupAsync(new BackupRequest([source]), new SyncProgress<BackupProgress>(reports.Add), Ct);

        var last = reports[^1];
        Assert.Equal((true, backup.Summary.Files, backup.Summary.BytesRead), (last.CountingFinished, last.TotalFiles, last.TotalBytes));
        Assert.Equal(last.TotalBytes, last.BytesRead + last.BytesReused);
        Assert.All(reports.Where(r => r.CountingFinished), r => Assert.True(r.BytesRead + r.BytesReused <= r.TotalBytes));
    }

    [Fact]
    public async Task A_count_that_fails_leaves_the_totals_unset_and_the_run_succeeds()
    {
        using var temp = new TempDirectory();
        var source = await ChangeDetectionTests.CreateSourceAsync(temp);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        repository.BackupPipeline = repository.BackupPipeline with { OnCounting = _ => throw new InvalidOperationException("The count broke.") };
        var reports = new List<BackupProgress>();

        var backup = await repository.BackupAsync(new BackupRequest([source]), new SyncProgress<BackupProgress>(reports.Add), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Empty(backup.Warnings);
        Assert.NotEmpty(reports);
        Assert.All(reports, r => Assert.Equal((false, 0L, 0L), (r.CountingFinished, r.TotalFiles, r.TotalBytes)));
    }

    [Fact]
    public async Task Cancelling_while_files_are_read_ends_the_run_cancelled_with_no_snapshot_visible()
    {
        using var temp = new TempDirectory();
        var source = await ChangeDetectionTests.CreateSourceAsync(temp);
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var result = await repository.BackupAsync(new BackupRequest([source]), new SyncProgress<BackupProgress>(p =>
        {
            // The count's report may come before anything is read.
            if (p.Files + p.BytesRead > 0)
            {
                cts.Cancel();
            }
        }), cts.Token);

        Assert.Equal(RunOutcome.Cancelled, result.Outcome);
        Assert.Null(result.SnapshotId);
        Assert.True(result.Summary.Files + result.Summary.BytesRead > 0, "The summary counts the work done before the cancel.");
        Assert.Empty(await backend.ListAsync("snapshots/", Ct).ToListAsync(Ct));
        await AssertRepositoryStillWorksAsync(repository, source, temp, "after-read-cancel");
    }

    [Fact]
    public async Task Cancelling_at_any_storage_operation_leaves_the_repository_valid_and_no_new_snapshot()
    {
        using var temp = new TempDirectory();
        var source = await ChangeDetectionTests.CreateSourceAsync(temp);
        var counting = new CancellingBackend(new InMemoryStorageBackend());
        var reference = await TestRepository.InitSmallAsync(counting, "pw", Ct);
        await reference.BackupAsync(new BackupRequest([source]), Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "sub", "notes.txt"), "edited", Ct);
        counting.Operations = 0;
        await reference.BackupAsync(new BackupRequest([source]), Ct);
        var operations = counting.Operations;
        Assert.True(operations > 5, $"Only {operations} storage operations.");

        var outcomes = new List<bool>();
        for (var cancelAt = 1; cancelAt <= operations; cancelAt++)
        {
            await File.WriteAllTextAsync(Path.Combine(source, "sub", "notes.txt"), $"edit {cancelAt}", Ct);
            var backend = new CancellingBackend(new InMemoryStorageBackend());
            var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
            await repository.BackupAsync(new BackupRequest([source]), Ct);
            await File.WriteAllTextAsync(Path.Combine(source, "sub", "notes.txt"), $"edited {cancelAt}", Ct);
            var before = await backend.ListAsync("snapshots/", Ct).ToListAsync(Ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            backend.Operations = 0;
            backend.CancelAt = (cancelAt, cts);

            var result = await repository.BackupAsync(new BackupRequest([source]), cts.Token);
            var completed = result.Outcome != RunOutcome.Cancelled;
            Assert.Equal(completed, result.SnapshotId is not null);

            backend.CancelAt = null;
            var after = await backend.ListAsync("snapshots/", Ct).ToListAsync(Ct);
            Assert.Equal(before.Count + (completed ? 1 : 0), after.Count);
            outcomes.Add(completed);
            await AssertRepositoryStillWorksAsync(repository, source, temp, $"restored-{cancelAt}");
        }

        // Cancelled up to the snapshot write; from the snapshot write on (only lock release follows) the run completes.
        var firstCompleted = outcomes.IndexOf(true);
        Assert.True(firstCompleted > operations / 2, $"Runs completed from operation {firstCompleted + 1} of {operations}.");
        Assert.All(outcomes[firstCompleted..], Assert.True);
        Assert.InRange(outcomes.Count - firstCompleted, 1, 2);
    }

    private static async Task AssertRepositoryStillWorksAsync(Repository repository, string source, TempDirectory temp, string target)
    {
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine(target)), Ct);
        TestData.AssertSameTree(source, temp.Combine(target, "source"));
    }

    /// <summary>Counts storage operations and cancels a token when a chosen one starts; the operation itself still runs.</summary>
    private sealed class CancellingBackend(IStorageBackend inner) : IStorageBackend
    {
        private int _operations;

        public int Operations
        {
            get => Volatile.Read(ref _operations);
            set => Volatile.Write(ref _operations, value);
        }

        public (int At, CancellationTokenSource Source)? CancelAt { get; set; }

        public Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
        {
            Tick();
            return inner.PutIfAbsentAsync(name, content, CancellationToken.None);
        }

        public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
        {
            Tick();
            return inner.GetAsync(name, CancellationToken.None);
        }

        public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default)
        {
            Tick();
            return inner.GetRangeAsync(name, offset, length, CancellationToken.None);
        }

        public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Tick();
            await foreach (var name in inner.ListAsync(prefix, CancellationToken.None))
            {
                yield return name;
            }
        }

        public Task DeleteAsync(string name, CancellationToken cancellationToken = default)
        {
            Tick();
            return inner.DeleteAsync(name, CancellationToken.None);
        }

        private void Tick()
        {
            var operation = Interlocked.Increment(ref _operations);
            if (CancelAt is { } cancel && cancel.At == operation)
            {
                cancel.Source.Cancel();
            }
        }
    }
}
