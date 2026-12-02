using ShadowBackup.Compression;
using ShadowBackup.Crypto;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Runs;
using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class ResumeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Func<StorageOperation, bool> PackPuts = operation =>
        operation.Kind == StorageOperationKind.Put && operation.Name.StartsWith(RepositoryLayout.DataPrefix, StringComparison.Ordinal);

    [Theory]
    [InlineData(FaultKind.PowerLoss)]
    [InlineData(FaultKind.Fail)]
    public async Task A_backup_after_an_interrupted_one_reuses_the_packs_it_already_wrote(FaultKind kind)
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var backend = new FaultInjectingBackend(new InMemoryStorageBackend());
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        repository.BackupPipeline = repository.BackupPipeline with { IndexEveryPacks = 2 };

        backend.Arm(new Fault(At: 9, kind, PackPuts));
        Assert.Equal(RunOutcome.Failed, (await repository.BackupAsync(new BackupRequest([source]), Ct)).Outcome);
        Assert.True(backend.Fired);
        backend.Arm(null);
        await RemoveLocksAsync(backend.Inner);

        var indexed = await IndexedPacksAsync(repository);
        Assert.True(indexed.Count >= 4, $"only {indexed.Count} packs of the interrupted run are indexed");
        Assert.True((await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct)).IsIntact);
        var reused = indexed.Values.SelectMany(blobs => blobs).Select(blob => blob.Id).ToHashSet();

        var resumed = await repository.BackupAsync(new BackupRequest([source]), Ct);

        // No blob the interrupted run already indexed is uploaded again.
        var after = await IndexedPacksAsync(repository);
        foreach (var (pack, blobs) in after.Where(pair => !indexed.ContainsKey(pair.Key)))
        {
            Assert.DoesNotContain(blobs, blob => reused.Contains(blob.Id));
        }

        // The new snapshot uses those packs: a prune that only drops unused packs keeps every one of them.
        await repository.PruneAsync(new PruneRequest { WasteThreshold = 1 }, Ct);
        var names = await NamesAsync(backend.Inner);
        Assert.All(indexed.Keys, pack => Assert.Contains(RepositoryLayout.PackName(pack), names));

        var target = temp.Combine("restore");
        Assert.Equal(RunOutcome.Succeeded, (await repository.RestoreAsync(new RestoreRequest(resumed.SnapshotId!, target), Ct)).Outcome);
        TestData.AssertSameTree(source, Path.Combine(target, "src"));
    }

    [Fact]
    public async Task A_backup_writes_an_index_file_every_few_packs()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var backend = new FaultInjectingBackend(new InMemoryStorageBackend());
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        repository.BackupPipeline = repository.BackupPipeline with { IndexEveryPacks = 3 };
        backend.Arm(null);

        await repository.BackupAsync(new BackupRequest([source]), Ct);

        var puts = backend.Trace.Where(operation => operation.Kind == StorageOperationKind.Put).ToList();
        var packs = puts.Count(PackPuts);
        var indexes = puts.Count(operation => operation.Name.StartsWith(RepositoryLayout.IndexPrefix, StringComparison.Ordinal));
        Assert.True(packs > 6, $"only {packs} packs");
        Assert.Equal((packs + 2) / 3, indexes);

        // Every index file lists only packs that were written before it.
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var put in puts)
        {
            if (PackPuts(put))
            {
                written.Add(put.Name);
            }
            else if (put.Name.StartsWith(RepositoryLayout.IndexPrefix, StringComparison.Ordinal))
            {
                using var compressor = new ZstdCompressor(3);
                var stored = await backend.Inner.GetAsync(put.Name, Ct);
                var document = SealedDocument.Open(put.Name, repository.Keys.EncKey, ObjectType.Index, stored, FormatJson.Default.IndexDocument, compressor);
                Assert.All(document.Packs, pack => Assert.Contains(RepositoryLayout.PackName(pack.Id), written));
            }
        }
    }

    [Fact]
    public void The_index_interval_must_be_positive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BackupPipelineOptions.Default with { IndexEveryPacks = 0 });
    }

    internal static async Task<string> CreateSourceAsync(TempDirectory temp)
    {
        var source = temp.Combine("src");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        for (var i = 0; i < 6; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(source, i % 2 == 0 ? "sub" : "", $"f{i}.bin"), TestData.Random(40_000, 100 + i), Ct);
        }

        return source;
    }

    internal static async Task RemoveLocksAsync(IStorageBackend backend)
    {
        foreach (var name in (await NamesAsync(backend)).Where(name => name.StartsWith(RepositoryLayout.LocksPrefix, StringComparison.Ordinal)))
        {
            await backend.DeleteAsync(name, Ct);
        }
    }

    private static async Task<IReadOnlyDictionary<string, List<IndexBlob>>> IndexedPacksAsync(Repository repository)
    {
        using var compressor = new ZstdCompressor(3);
        return (await RepositoryIndex.LoadAsync(repository.Backend, repository.Keys, compressor, Ct)).Packs;
    }

    private static Task<List<string>> NamesAsync(IStorageBackend backend) => PruneTests.NamesAsync(backend);
}
