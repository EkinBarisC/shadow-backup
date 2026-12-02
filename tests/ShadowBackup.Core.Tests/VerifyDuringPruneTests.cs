using ShadowBackup.Format;
using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>Verify takes no lock, but must not report the transient state of a running prune as damage.</summary>
public sealed class VerifyDuringPruneTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Verify_refuses_to_start_while_a_prune_holds_its_exclusive_lock_and_runs_beside_shared_locks()
    {
        using var temp = new TempDirectory();
        var (repository, _, _) = await PruneTests.RepositoryWithForgottenDataAsync(temp, new InMemoryStorageBackend());

        await using (await repository.LockAsync(exclusive: false, "backup", Ct))
        {
            Assert.True((await repository.VerifyAsync(new VerifyRequest(), Ct)).IsIntact);
        }

        await using (await repository.LockAsync(exclusive: true, "prune", Ct))
        {
            var error = await Assert.ThrowsAsync<RepositoryException>(() => repository.VerifyAsync(new VerifyRequest(), Ct));
            Assert.Equal(RepositoryError.Locked, error.Error);
        }
    }

    [Fact]
    public async Task A_prune_that_runs_while_verify_reads_packs_is_reported_as_a_lock_conflict_not_as_damage()
    {
        using var temp = new TempDirectory();
        var inner = new InMemoryStorageBackend();
        var (pruner, _, _) = await PruneTests.RepositoryWithForgottenDataAsync(temp, inner);
        var backend = new PruneOnFirstPackReadBackend(inner, pruner);
        var verifier = await Repository.OpenAsync(backend, Credential.FromPassword("pw"), Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(() => verifier.VerifyAsync(new VerifyRequest { ReadData = true }, Ct));

        Assert.True(backend.Pruned);
        Assert.Equal(RepositoryError.Locked, error.Error);
        Assert.Contains("verify again", error.Message, StringComparison.Ordinal);
        Assert.True((await verifier.VerifyAsync(new VerifyRequest { ReadData = true }, Ct)).IsIntact);
    }

    /// <summary>Runs a whole prune, through another repository instance, the first time verify reads a pack.</summary>
    private sealed class PruneOnFirstPackReadBackend(IStorageBackend inner, Repository pruner) : IStorageBackend
    {
        public bool Pruned { get; private set; }

        public Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
            inner.PutIfAbsentAsync(name, content, cancellationToken);

        public async Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
        {
            if (!Pruned && name.StartsWith(RepositoryLayout.DataPrefix, StringComparison.Ordinal))
            {
                Pruned = true;
                await pruner.PruneAsync(new PruneRequest { WasteThreshold = 0 }, cancellationToken);
            }

            return await inner.GetAsync(name, cancellationToken);
        }

        public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default) =>
            inner.GetRangeAsync(name, offset, length, cancellationToken);

        public IAsyncEnumerable<string> ListAsync(string prefix, CancellationToken cancellationToken = default) => inner.ListAsync(prefix, cancellationToken);

        public Task DeleteAsync(string name, CancellationToken cancellationToken = default) => inner.DeleteAsync(name, cancellationToken);
    }
}
