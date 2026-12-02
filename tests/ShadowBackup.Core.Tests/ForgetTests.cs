using ShadowBackup.Format;
using ShadowBackup.Locks;
using ShadowBackup.Snapshots;
using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class ForgetTests
{
    private static readonly RetentionPolicy KeepDaily2 = new()
    {
        KeepLast = 0,
        KeepHourly = 0,
        KeepDaily = 2,
        KeepWeekly = 0,
        KeepMonthly = 0,
        KeepYearly = 0,
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Forget_deletes_only_the_snapshot_files_the_policy_drops_and_kept_snapshots_still_restore()
    {
        using var temp = new TempDirectory();
        var (repository, source, ids) = await RepositoryWithDailySnapshotsAsync(temp, days: 4);
        var before = await NamesAsync(repository.Backend);

        var reports = new List<ForgetProgress>();

        var result = await repository.ForgetAsync(new ForgetRequest(KeepDaily2), new SyncProgress<ForgetProgress>(reports.Add), Ct);

        Assert.False(result.DryRun);
        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Empty(result.Warnings);
        Assert.Equal((2, 2), (result.Kept, result.Removed));
        Assert.Equal([new ForgetProgress(2, 1), new ForgetProgress(2, 2)], reports);
        var after = await NamesAsync(repository.Backend);
        Assert.Equal(before.Except([RepositoryLayout.SnapshotName(ids[0]), RepositoryLayout.SnapshotName(ids[1])]), after);
        Assert.Equal(ids[2..], (await repository.ListSnapshotsAsync(cancellationToken: Ct)).Select(s => s.Id));
        foreach (var id in ids[2..])
        {
            var target = temp.Combine("restore-" + id[..8]);
            await repository.RestoreAsync(new RestoreRequest(id, target), Ct);
            TestData.AssertSameTree(source, Path.Combine(target, "src"));
        }

        var verify = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);
        Assert.True(verify.IsIntact, string.Join(Environment.NewLine, verify.Problems));
        Assert.Empty(await repository.ListLocksAsync(Ct));
    }

    [Fact]
    public async Task A_cancelled_forget_ends_cancelled_after_the_snapshots_deleted_so_far()
    {
        using var temp = new TempDirectory();
        var (repository, _, ids) = await RepositoryWithDailySnapshotsAsync(temp, days: 4);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var result = await repository.ForgetAsync(new ForgetRequest(KeepDaily2), new SyncProgress<ForgetProgress>(_ => cts.Cancel()), cts.Token);

        Assert.Equal(RunOutcome.Cancelled, result.Outcome);
        Assert.Equal(ids[1..], (await repository.ListSnapshotsAsync(cancellationToken: Ct)).Select(s => s.Id));
        Assert.Empty(await repository.ListLocksAsync(Ct));
    }

    [Fact]
    public async Task A_dry_run_reports_the_same_decisions_and_deletes_nothing()
    {
        using var temp = new TempDirectory();
        var (repository, _, ids) = await RepositoryWithDailySnapshotsAsync(temp, days: 3);
        var before = await NamesAsync(repository.Backend);

        var result = await repository.ForgetAsync(new ForgetRequest(KeepDaily2) { DryRun = true }, Ct);

        Assert.True(result.DryRun);
        var decisions = result.Groups.Single().Decisions;
        Assert.Equal(ids, decisions.Select(d => d.Snapshot.Id));
        Assert.Equal([false, true, true], decisions.Select(d => d.Keep));
        Assert.Equal(before, await NamesAsync(repository.Backend));
    }

    [Fact]
    public async Task Snapshots_outside_the_filter_are_left_alone()
    {
        using var temp = new TempDirectory();
        var (repository, _, ids) = await RepositoryWithDailySnapshotsAsync(temp, days: 3, tagged: 2);

        var result = await repository.ForgetAsync(new ForgetRequest(KeepDaily2 with { KeepDaily = 1 }) { Filter = new SnapshotFilter { Tags = ["t"] } }, Ct);

        Assert.Equal((1, 1), (result.Kept, result.Removed));
        Assert.Equal([ids[0], ids[2]], (await repository.ListSnapshotsAsync(cancellationToken: Ct)).Select(s => s.Id));
    }

    [Fact]
    public async Task Forget_runs_alongside_a_shared_lock_but_not_an_exclusive_one()
    {
        using var temp = new TempDirectory();
        var (repository, _, _) = await RepositoryWithDailySnapshotsAsync(temp, days: 3);

        await using (await repository.LockAsync(exclusive: false, "backup", Ct))
        {
            Assert.Equal(1, (await repository.ForgetAsync(new ForgetRequest(KeepDaily2), Ct)).Removed);
        }

        await using var prune = await repository.LockAsync(exclusive: true, "prune", Ct);
        var error = await Assert.ThrowsAsync<RepositoryException>(() => repository.ForgetAsync(new ForgetRequest(KeepDaily2 with { KeepDaily = 1 }), Ct));
        Assert.Equal(RepositoryError.Locked, error.Error);
        Assert.Equal(2, (await repository.ListSnapshotsAsync(cancellationToken: Ct)).Count);
    }

    [Fact]
    public async Task Forget_holds_a_shared_forget_lock_while_deleting()
    {
        using var temp = new TempDirectory();
        var backend = new LockObservingBackend(new InMemoryStorageBackend());
        var (repository, _, _) = await RepositoryWithDailySnapshotsAsync(temp, days: 3, backend);
        backend.Repository = repository;

        await repository.ForgetAsync(new ForgetRequest(KeepDaily2), Ct);

        var held = Assert.Single(backend.LocksSeenAtSnapshotDelete);
        Assert.Equal((false, "forget"), (held.Exclusive, held.Operation));
    }

    /// <summary>One backup, then copies of its snapshot dated one day apart at noon UTC, oldest first.</summary>
    private static async Task<(Repository Repository, string Source, string[] Ids)> RepositoryWithDailySnapshotsAsync(
        TempDirectory temp, int days, IStorageBackend? backend = null, int tagged = 0)
    {
        var source = temp.Combine("src");
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(Path.Combine(source, "a.bin"), TestData.Random(20_000, 1), Ct);
        var repository = await TestRepository.InitSmallAsync(backend ?? new InMemoryStorageBackend(), "pw", Ct);
        repository.TimeZone = TimeZoneInfo.Utc;
        var first = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var store = new SnapshotStore(repository.Backend, repository.Keys);
        var template = await store.ReadAsync(first.SnapshotId!, Ct);
        await repository.Backend.DeleteAsync(RepositoryLayout.SnapshotName(first.SnapshotId!), Ct);

        var ids = new string[days];
        for (var day = 0; day < days; day++)
        {
            var snapshot = template with
            {
                Time = new DateTimeOffset(2026, 11, 1 + day, 12, 0, 0, TimeSpan.Zero),
                Tags = day >= days - tagged ? ["t"] : [],
            };
            ids[day] = await store.WriteAsync(snapshot, Ct);
        }

        return (repository, source, ids);
    }

    private static async Task<List<string>> NamesAsync(IStorageBackend backend)
    {
        var names = new List<string>();
        await foreach (var name in backend.ListAsync(string.Empty, Ct))
        {
            names.Add(name);
        }

        return names;
    }

    /// <summary>Records the locks present whenever a snapshot file is deleted.</summary>
    private sealed class LockObservingBackend(IStorageBackend inner) : IStorageBackend
    {
        public Repository? Repository { get; set; }

        public List<LockInfo> LocksSeenAtSnapshotDelete { get; } = [];

        public Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
            inner.PutIfAbsentAsync(name, content, cancellationToken);

        public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default) => inner.GetAsync(name, cancellationToken);

        public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default) =>
            inner.GetRangeAsync(name, offset, length, cancellationToken);

        public IAsyncEnumerable<string> ListAsync(string prefix, CancellationToken cancellationToken = default) => inner.ListAsync(prefix, cancellationToken);

        public async Task DeleteAsync(string name, CancellationToken cancellationToken = default)
        {
            if (Repository is not null && name.StartsWith(RepositoryLayout.SnapshotsPrefix, StringComparison.Ordinal))
            {
                LocksSeenAtSnapshotDelete.AddRange(await Repository.ListLocksAsync(cancellationToken));
            }

            await inner.DeleteAsync(name, cancellationToken);
        }
    }
}
