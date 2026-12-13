using ShadowBackup.Format;
using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class PruneTests
{
    private static readonly RetentionPolicy KeepLast1 = new()
    {
        KeepLast = 1,
        KeepHourly = 0,
        KeepDaily = 0,
        KeepWeekly = 0,
        KeepMonthly = 0,
        KeepYearly = 0,
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Prune_after_forget_frees_space_and_the_kept_snapshot_still_verifies_and_restores()
    {
        using var temp = new TempDirectory();
        var (repository, source, kept) = await RepositoryWithForgottenDataAsync(temp, new InMemoryStorageBackend());
        var before = await StoredBytesAsync(repository.Backend, RepositoryLayout.DataPrefix);

        var reports = new List<PruneProgress>();

        var result = await repository.PruneAsync(new PruneRequest(), new SyncProgress<PruneProgress>(reports.Add), Ct);

        Assert.False(result.DryRun);
        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Empty(result.Warnings);
        Assert.True(result.Summary.PacksDeleted > 0);
        Assert.Equal(reports.OrderBy(r => r.Phase), reports);
        Assert.Equal(PrunePhase.Mark, reports[0].Phase);
        Assert.Equal(PrunePhase.Delete, reports[^1].Phase);
        Assert.Equal(reports[^1].Total, reports[^1].Done);
        var after = await StoredBytesAsync(repository.Backend, RepositoryLayout.DataPrefix);
        Assert.True(after < before, $"{after} >= {before}");
        Assert.Equal(before - after, result.Summary.BytesFreed);
        await AssertKeptSnapshotIntactAsync(temp, repository, source, kept);
        Assert.Empty(await repository.ListLocksAsync(Ct));
    }

    [Fact]
    public async Task Partly_used_packs_are_repacked_only_above_the_waste_threshold()
    {
        using var temp = new TempDirectory();
        var (repository, source, kept) = await RepositoryWithForgottenDataAsync(temp, new InMemoryStorageBackend());

        var never = await repository.PruneAsync(new PruneRequest { WasteThreshold = 1 }, Ct);
        Assert.Equal((0, 0), (never.Summary.PacksRepacked, never.Summary.PacksWritten));
        Assert.True(never.Summary.BlobsUnused > 0, "the partly used packs should still hold unused blobs");

        var always = await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);
        Assert.True(always.Summary.PacksRepacked > 0);
        Assert.True(always.Summary.PacksWritten > 0);
        Assert.True(always.Summary.BytesRepacked > 0);
        Assert.Equal(0, always.Summary.PacksDeleted);
        await AssertKeptSnapshotIntactAsync(temp, repository, source, kept);

        var again = await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);
        Assert.Equal(0, again.Summary.BlobsUnused);
    }

    [Fact]
    public async Task The_waste_threshold_must_be_a_share()
    {
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.PruneAsync(new PruneRequest { WasteThreshold = 1.5 }, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.PruneAsync(new PruneRequest { WasteThreshold = -0.1 }, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.PruneAsync(new PruneRequest { WasteThreshold = double.NaN }, Ct));
    }

    [Fact]
    public async Task Prune_with_nothing_to_reclaim_changes_nothing()
    {
        using var temp = new TempDirectory();
        var (repository, _, _) = await RepositoryWithForgottenDataAsync(temp, new InMemoryStorageBackend());
        await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);
        var before = await NamesAsync(repository.Backend);

        var result = await repository.PruneAsync(new PruneRequest(), Ct);

        Assert.Equal(before, await NamesAsync(repository.Backend));
        Assert.Equal((0, 0, 0, 0L), (result.Summary.PacksDeleted, result.Summary.PacksRepacked, result.Summary.IndexFilesDeleted, result.Summary.BytesFreed));
    }

    [Fact]
    public async Task A_prune_reports_every_step_of_the_protocol_in_order()
    {
        using var temp = new TempDirectory();
        var (repository, _, _) = await RepositoryWithForgottenDataAsync(temp, new InMemoryStorageBackend());
        var reports = new List<PruneProgress>();

        await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, new SyncProgress<PruneProgress>(reports.Add), Ct);

        Assert.Equal(
            [PrunePhase.Mark, PrunePhase.Plan, PrunePhase.Repack, PrunePhase.Reindex, PrunePhase.Delete],
            reports.Select(r => r.Phase).Distinct());
        Assert.Equal(reports.OrderBy(r => r.Phase), reports);
    }

    [Fact]
    public async Task A_prune_with_nothing_to_do_reports_only_mark_and_plan()
    {
        using var temp = new TempDirectory();
        var (repository, _, _) = await RepositoryWithForgottenDataAsync(temp, new InMemoryStorageBackend());
        await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);
        var reports = new List<PruneProgress>();

        var result = await repository.PruneAsync(new PruneRequest(), new SyncProgress<PruneProgress>(reports.Add), Ct);

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Equal([PrunePhase.Mark, PrunePhase.Plan], reports.Select(r => r.Phase).Distinct());
    }

    [Fact]
    public async Task A_dry_run_reports_what_the_real_run_then_does_and_changes_nothing()
    {
        using var temp = new TempDirectory();
        var (repository, _, _) = await RepositoryWithForgottenDataAsync(temp, new InMemoryStorageBackend());
        var before = await NamesAsync(repository.Backend);
        var bytesBefore = await StoredBytesAsync(repository.Backend, RepositoryLayout.DataPrefix);

        PruneResult dry;
        await using (await repository.LockAsync(exclusive: false, "backup", Ct))
        {
            // A dry run takes no lock, so a running backup does not block it.
            dry = await repository.PruneAsync(new PruneRequest { WasteThreshold = 0, DryRun = true }, Ct);
        }

        Assert.True(dry.DryRun);
        Assert.Equal(before, await NamesAsync(repository.Backend));
        Assert.True(dry.Summary.BytesRepacked > 0);

        var real = await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);

        Assert.False(real.DryRun);
        Assert.Equal(dry.Summary with { Duration = default }, real.Summary with { Duration = default });
        Assert.Equal(bytesBefore - await StoredBytesAsync(repository.Backend, RepositoryLayout.DataPrefix), dry.Summary.BytesFreed);
    }

    [Fact]
    public async Task Packs_no_index_lists_are_deleted()
    {
        using var temp = new TempDirectory();
        var backend = new RecordingBackend(new InMemoryStorageBackend());
        var (repository, source, kept) = await RepositoryWithForgottenDataAsync(temp, backend);
        await File.WriteAllBytesAsync(Path.Combine(source, "new.bin"), TestData.Random(40_000, 9), Ct);
        backend.FailPut = name => name.StartsWith(RepositoryLayout.IndexPrefix, StringComparison.Ordinal);
        Assert.Equal(RunOutcome.Failed, (await repository.BackupAsync(new BackupRequest([source]), Ct)).Outcome);
        backend.FailPut = _ => false;
        File.Delete(Path.Combine(source, "new.bin"));
        Assert.True((await repository.VerifyAsync(new VerifyRequest(), Ct)).Summary.UnreferencedPacks > 0);

        var result = await repository.PruneAsync(new PruneRequest(), Ct);

        Assert.True(result.Summary.UnreferencedPacksDeleted > 0);
        Assert.Equal(0, (await repository.VerifyAsync(new VerifyRequest(), Ct)).Summary.UnreferencedPacks);
        await AssertKeptSnapshotIntactAsync(temp, repository, source, kept);
    }

    [Fact]
    public async Task Prune_refuses_to_run_while_a_backup_holds_its_lock_and_holds_an_exclusive_lock_while_deleting()
    {
        using var temp = new TempDirectory();
        var backend = new ObservingBackend(new InMemoryStorageBackend());
        var (repository, _, _) = await RepositoryWithForgottenDataAsync(temp, backend);
        var before = await NamesAsync(repository.Backend);

        await using (await repository.LockAsync(exclusive: false, "backup", Ct))
        {
            var error = await Assert.ThrowsAsync<RepositoryException>(() => repository.PruneAsync(new PruneRequest(), Ct));
            Assert.Equal(RepositoryError.Locked, error.Error);
        }

        Assert.Equal(before, await NamesAsync(repository.Backend));

        var locksAtDelete = new List<LockInfo>();
        backend.OnDelete = async name =>
        {
            if (!name.StartsWith(RepositoryLayout.LocksPrefix, StringComparison.Ordinal))
            {
                locksAtDelete.AddRange(await repository.ListLocksAsync(Ct));
            }
        };
        await repository.PruneAsync(new PruneRequest(), Ct);

        Assert.NotEmpty(locksAtDelete);
        Assert.All(locksAtDelete, held => Assert.Equal((true, "prune"), (held.Exclusive, held.Operation)));
    }

    [Fact]
    public async Task Damaged_data_aborts_prune_before_anything_is_deleted()
    {
        using var temp = new TempDirectory();
        var (repository, _, _) = await RepositoryWithForgottenDataAsync(temp, new InMemoryStorageBackend());
        foreach (var name in await NamesAsync(repository.Backend))
        {
            if (name.StartsWith(RepositoryLayout.DataPrefix, StringComparison.Ordinal))
            {
                var bytes = await repository.Backend.GetAsync(name, Ct);
                bytes[0] ^= 0xFF;
                await repository.Backend.DeleteAsync(name, Ct);
                await repository.Backend.PutIfAbsentAsync(name, bytes, Ct);
            }
        }

        var before = await NamesAsync(repository.Backend);

        var error = await Assert.ThrowsAsync<RepositoryException>(() => repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct));

        Assert.Equal(RepositoryError.Corrupt, error.Error);
        Assert.Equal(before, await NamesAsync(repository.Backend));
    }

    [Fact]
    public async Task A_prune_interrupted_at_any_write_leaves_the_kept_snapshot_intact_and_the_next_prune_finishes_the_job()
    {
        using var temp = new TempDirectory();
        var pristine = new InMemoryStorageBackend();
        var (_, source, kept) = await RepositoryWithForgottenDataAsync(temp, pristine);

        var counting = new ObservingBackend(await CopyAsync(pristine));
        await (await OpenAsync(counting)).PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);
        Assert.True(counting.Writes > 5, $"only {counting.Writes} writes");

        for (var crashAt = 0; crashAt < counting.Writes; crashAt++)
        {
            var copy = await CopyAsync(pristine);
            var crashing = new ObservingBackend(copy) { CrashAtWrite = crashAt };
            var crashed = await OpenAndPruneAsync(crashing);
            // A crash at the last write, the lock release, leaves a finished prune and a lock that stays until stale.
            Assert.True(
                crashed.Outcome == RunOutcome.Failed && crashed.Error is not null
                || crashed.Outcome == RunOutcome.CompletedWithWarnings && crashAt == counting.Writes - 1,
                $"crash at write {crashAt}: {crashed.Outcome}");

            // The crashed process's lock stays behind; a user would remove it once it is stale.
            foreach (var name in (await NamesAsync(copy)).Where(n => n.StartsWith(RepositoryLayout.LocksPrefix, StringComparison.Ordinal)))
            {
                await copy.DeleteAsync(name, Ct);
            }

            var repository = await OpenAsync(copy);
            await AssertKeptSnapshotIntactAsync(temp, repository, source, kept);
            await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);
            var verify = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);
            Assert.True(verify.IsIntact, $"crash at write {crashAt}: " + string.Join(Environment.NewLine, verify.Problems));
            Assert.Equal(0, verify.Summary.UnreferencedPacks);
            Assert.Equal(0, (await repository.PruneAsync(new PruneRequest { WasteThreshold = 0, DryRun = true }, Ct)).Summary.BlobsUnused);
        }

        static async Task<PruneResult> OpenAndPruneAsync(IStorageBackend backend) =>
            await (await OpenAsync(backend)).PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);
    }

    private static Task<Repository> OpenAsync(IStorageBackend backend) => Repository.OpenAsync(backend, Credential.FromPassword("pw"), Ct);

    private static async Task<InMemoryStorageBackend> CopyAsync(InMemoryStorageBackend source)
    {
        var copy = new InMemoryStorageBackend();
        foreach (var name in await NamesAsync(source))
        {
            await copy.PutIfAbsentAsync(name, await source.GetAsync(name, Ct), Ct);
        }

        return copy;
    }

    /// <summary>
    /// Backs up three files, then replaces one and deletes another, backs up again and forgets the first snapshot,
    /// so the data of the replaced and deleted files is referenced by no snapshot.
    /// </summary>
    internal static async Task<(Repository Repository, string Source, string KeptId)> RepositoryWithForgottenDataAsync(
        TempDirectory temp, IStorageBackend backend)
    {
        var source = temp.Combine("src");
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(Path.Combine(source, "keep.bin"), TestData.Random(40_000, 1), Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "change.bin"), TestData.Random(40_000, 2), Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "delete.bin"), TestData.Random(40_000, 3), Ct);
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);

        await File.WriteAllBytesAsync(Path.Combine(source, "change.bin"), TestData.Random(40_000, 4), Ct);
        File.Delete(Path.Combine(source, "delete.bin"));
        var second = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await repository.ForgetAsync(new ForgetRequest(KeepLast1), Ct);
        return (repository, source, second.SnapshotId!);
    }

    internal static async Task AssertKeptSnapshotIntactAsync(TempDirectory temp, Repository repository, string source, string kept)
    {
        var verify = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);
        Assert.True(verify.IsIntact, string.Join(Environment.NewLine, verify.Problems));
        var target = temp.Combine("restore-" + Guid.NewGuid().ToString("N"));
        var restore = await repository.RestoreAsync(new RestoreRequest(kept, target), Ct);
        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
        TestData.AssertSameTree(source, Path.Combine(target, "src"));
    }

    internal static async Task<long> StoredBytesAsync(IStorageBackend backend, string prefix)
    {
        long total = 0;
        await foreach (var name in backend.ListAsync(prefix, Ct))
        {
            total += (await backend.GetAsync(name, Ct)).Length;
        }

        return total;
    }

    internal static async Task<List<string>> NamesAsync(IStorageBackend backend)
    {
        var names = new List<string>();
        await foreach (var name in backend.ListAsync(string.Empty, Ct))
        {
            names.Add(name);
        }

        return names;
    }

    /// <summary>
    /// Counts writes (puts and deletes), runs a callback before each delete, and can simulate a power cut: the write
    /// numbered <see cref="CrashAtWrite"/> (0-based) and every operation after it fail without effect.
    /// </summary>
    private sealed class ObservingBackend(IStorageBackend inner) : IStorageBackend
    {
        private bool _crashed;

        public int Writes { get; private set; }

        public int? CrashAtWrite { get; init; }

        public Func<string, Task>? OnDelete { get; set; }

        public async Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
        {
            Write();
            return await inner.PutIfAbsentAsync(name, content, cancellationToken);
        }

        public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
        {
            ThrowIfCrashed();
            return inner.GetAsync(name, cancellationToken);
        }

        public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default)
        {
            ThrowIfCrashed();
            return inner.GetRangeAsync(name, offset, length, cancellationToken);
        }

        public IAsyncEnumerable<string> ListAsync(string prefix, CancellationToken cancellationToken = default)
        {
            ThrowIfCrashed();
            return inner.ListAsync(prefix, cancellationToken);
        }

        public async Task DeleteAsync(string name, CancellationToken cancellationToken = default)
        {
            Write();
            if (OnDelete is not null)
            {
                await OnDelete(name);
            }

            await inner.DeleteAsync(name, cancellationToken);
        }

        private void Write()
        {
            ThrowIfCrashed();
            if (Writes++ == CrashAtWrite)
            {
                _crashed = true;
                ThrowIfCrashed();
            }
        }

        private void ThrowIfCrashed()
        {
            if (_crashed)
            {
                throw new IOException("Simulated power loss.");
            }
        }
    }
}
