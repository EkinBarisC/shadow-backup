using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class VerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_healthy_repository_verifies_without_problems_structurally_and_by_reading_all_data()
    {
        using var temp = new TempDirectory();
        var (repository, _, backups) = await TwoSnapshotsAsync(temp);

        var structural = await repository.VerifyAsync(new VerifyRequest(), Ct);
        var full = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);

        Assert.Empty(structural.Problems);
        Assert.True(structural.IsIntact);
        Assert.Equal(RunOutcome.Succeeded, structural.Outcome);
        Assert.Empty(structural.Warnings);
        Assert.Equal(2, structural.Summary.Snapshots);
        Assert.Equal(0, structural.Summary.PacksDataRead);
        Assert.Empty(full.Problems);
        Assert.Equal(full.Summary.Packs, full.Summary.PacksDataRead);
        Assert.True(full.Summary.BlobsRead > 0);
        Assert.Equal(2, backups.Length);
    }

    [Fact]
    public async Task Verify_reports_progress_over_every_pack_and_snapshot()
    {
        using var temp = new TempDirectory();
        var (repository, _, _) = await TwoSnapshotsAsync(temp);
        var reports = new List<VerifyProgress>();

        var result = await repository.VerifyAsync(new VerifyRequest(), new SyncProgress<VerifyProgress>(reports.Add), Ct);

        Assert.True(reports.Count > 3);
        Assert.Equal(reports.OrderBy(r => r.PacksChecked).ThenBy(r => r.SnapshotsChecked), reports);
        Assert.Equal((result.Summary.Packs, result.Summary.Packs, result.Summary.Snapshots), (reports[^1].Packs, reports[^1].PacksChecked, reports[^1].SnapshotsChecked));
    }

    [Fact]
    public async Task A_cancelled_verify_ends_cancelled_and_is_not_reported_intact()
    {
        using var temp = new TempDirectory();
        var (repository, _, _) = await TwoSnapshotsAsync(temp);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var result = await repository.VerifyAsync(new VerifyRequest(), new SyncProgress<VerifyProgress>(_ => cts.Cancel()), cts.Token);

        Assert.Equal(RunOutcome.Cancelled, result.Outcome);
        Assert.False(result.IsIntact);
    }

    [Fact]
    public async Task Links_in_a_snapshot_are_not_reported_as_problems()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("src");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        TestData.CreateJunction(Path.Combine(source, "junction"), temp.Path);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);

        var result = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);

        Assert.Empty(result.Problems);
    }

    [Fact]
    public async Task A_flipped_byte_in_any_pack_is_found_by_structural_verify_and_names_the_affected_snapshots_and_files()
    {
        using var temp = new TempDirectory();
        var (original, backend, backups) = await TwoSnapshotsAsync(temp);
        var blobOffsets = await BlobMiddlesByPackAsync(original);
        var affected = new List<VerifyAffected>();

        foreach (var pack in await backend.ListAsync("data/", Ct).ToListAsync(Ct))
        {
            var (copy, repository) = await CopyAsync(backend);
            // Every blob of the pack, since the order of blobs within a pack is not fixed.
            foreach (var position in blobOffsets[pack])
            {
                await FlipByteAsync(copy, pack, position);
            }

            var result = await repository.VerifyAsync(new VerifyRequest(), Ct);

            Assert.Equal(RunOutcome.Failed, result.Outcome);
            var problem = Assert.Single(result.Problems, p => p.Subject == pack);
            Assert.NotEmpty(problem.Affected);
            affected.AddRange(problem.Affected);
        }

        string[] files = [Path.Join("docs", "a.bin"), Path.Join("docs", "sub", "b.bin"), Path.Join("docs", "c.bin")];
        Assert.All(files, file => Assert.Contains(affected, a => a.Path == file));
        Assert.Contains(new VerifyAffected(backups[0].SnapshotId!, Path.Join("docs", "a.bin")), affected);
        Assert.Contains(new VerifyAffected(backups[1].SnapshotId!, Path.Join("docs", "a.bin")), affected);
        Assert.DoesNotContain(new VerifyAffected(backups[0].SnapshotId!, Path.Join("docs", "c.bin")), affected);
    }

    [Fact]
    public async Task Flipping_any_byte_of_a_pack_index_snapshot_or_key_file_is_always_detected()
    {
        using var temp = new TempDirectory();
        var (_, backend, _) = await TwoSnapshotsAsync(temp);
        var random = new Random(18);

        foreach (var prefix in new[] { "data/", "index/", "snapshots/", "keys/" })
        {
            foreach (var name in await backend.ListAsync(prefix, Ct).ToListAsync(Ct))
            {
                var length = (await backend.GetAsync(name, Ct)).Length;
                foreach (var position in new[] { 0, length - 1, random.Next(length), random.Next(length) })
                {
                    var (copy, _) = await CopyAsync(backend);
                    await FlipByteAsync(copy, name, position);

                    Repository repository;
                    try
                    {
                        repository = await Repository.OpenAsync(copy, Credential.FromPassword("pw"), Ct);
                    }
                    catch (RepositoryException ex) when (ex.Error == RepositoryError.Corrupt && name.StartsWith("keys/", StringComparison.Ordinal))
                    {
                        // The password's own key file: opening already reports the damage, naming the file.
                        Assert.Contains(name, ex.Message, StringComparison.Ordinal);
                        continue;
                    }

                    var result = await repository.VerifyAsync(new VerifyRequest(), Ct);
                    Assert.Contains(result.Problems, p => p.Subject == name);
                }
            }
        }
    }

    [Fact]
    public async Task A_damaged_password_key_file_is_reported_as_corrupt_rather_than_as_a_wrong_password()
    {
        var backend = new InMemoryStorageBackend();
        await TestRepository.InitAsync(backend, "pw", Ct);
        foreach (var name in await backend.ListAsync("keys/", Ct).ToListAsync(Ct))
        {
            var text = System.Text.Encoding.UTF8.GetString(await backend.GetAsync(name, Ct));
            if (!text.Contains("\"password\"", StringComparison.Ordinal))
            {
                continue;
            }

            // Still valid JSON and base64, so only the content hash and the failed unwrap give it away.
            var wrapped = text.IndexOf("\"wrapped\":\"", StringComparison.Ordinal) + 20;
            var tampered = text[..wrapped] + (text[wrapped] == 'A' ? 'B' : 'A') + text[(wrapped + 1)..];
            await backend.DeleteAsync(name, Ct);
            await backend.PutIfAbsentAsync(name, System.Text.Encoding.UTF8.GetBytes(tampered), Ct);

            var error = await Assert.ThrowsAsync<RepositoryException>(() => Repository.OpenAsync(backend, Credential.FromPassword("pw"), Ct));

            Assert.Equal(RepositoryError.Corrupt, error.Error);
            Assert.Contains(name, error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_damaged_index_or_snapshot_names_what_it_puts_at_risk()
    {
        using var temp = new TempDirectory();
        var (_, backend, backups) = await TwoSnapshotsAsync(temp);

        var (copy, repository) = await CopyAsync(backend);
        var snapshot = "snapshots/" + backups[0].SnapshotId;
        await FlipByteAsync(copy, snapshot, position: 30);
        foreach (var index in await copy.ListAsync("index/", Ct).ToListAsync(Ct))
        {
            await FlipByteAsync(copy, index, position: 30);
        }

        var result = await repository.VerifyAsync(new VerifyRequest(), Ct);

        Assert.Equal([new VerifyAffected(backups[0].SnapshotId!, null)], Assert.Single(result.Problems, p => p.Subject == snapshot).Affected);
        Assert.Contains(result.Problems, p => p.Subject.StartsWith("index/", StringComparison.Ordinal));
        Assert.Contains(result.Problems, p => p.Affected.Contains(new VerifyAffected(backups[1].SnapshotId!, null)));
    }

    [Fact]
    public async Task A_missing_pack_is_reported_with_the_files_it_held()
    {
        using var temp = new TempDirectory();
        var (repository, backend, backups) = await TwoSnapshotsAsync(temp);
        var largest = await LargestPackAsync(backend);
        await backend.DeleteAsync(largest, Ct);

        var result = await repository.VerifyAsync(new VerifyRequest(), Ct);

        var problem = Assert.Single(result.Problems);
        Assert.Equal(largest, problem.Subject);
        Assert.Contains("missing", problem.Message, StringComparison.Ordinal);
        Assert.Contains(problem.Affected, a => a.SnapshotId == backups[1].SnapshotId && a.Path is not null);
    }

    [Fact]
    public async Task Packs_left_by_a_failed_backup_are_counted_as_unreferenced_but_are_not_a_problem()
    {
        using var temp = new TempDirectory();
        var file = temp.Combine("file.bin");
        await File.WriteAllBytesAsync(file, TestData.Random(20_000, seed: 4), Ct);
        var backend = new RecordingBackend(new InMemoryStorageBackend()) { FailPut = name => name.StartsWith("index/", StringComparison.Ordinal) };
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        Assert.Equal(RunOutcome.Failed, (await repository.BackupAsync(new BackupRequest([file]), Ct)).Outcome);

        var result = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);

        Assert.True(result.IsIntact);
        Assert.True(result.Summary.UnreferencedPacks > 0);
    }

    [Fact]
    public async Task Data_verify_finds_a_blob_that_does_not_match_its_Blob_ID_which_structural_verify_cannot_see()
    {
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        // A well-formed pack, correctly named and indexed, whose only blob holds other content than its ID claims.
        var claimed = Format.BlobId.Compute(repository.Keys.MacKey, "claimed"u8);
        var builder = new Packs.PackBuilder(Format.BlobType.Data);
        builder.Add(claimed, Crypto.Envelope.Seal(repository.Keys.EncKey, Crypto.ObjectType.DataBlob, "stored!"u8), compressed: false, rawLength: 7);
        var pack = builder.Finish(repository.Keys.EncKey);
        var packId = Format.RepositoryLayout.ContentId(pack);
        await backend.PutIfAbsentAsync(Format.RepositoryLayout.PackName(packId), pack, Ct);
        using var compressor = new Compression.ZstdCompressor(3);
        var index = Format.SealedDocument.Seal(
            repository.Keys.EncKey,
            Crypto.ObjectType.Index,
            new Format.IndexDocument([], [new Format.IndexPack(packId, builder.Blobs)]),
            Format.FormatJson.Default.IndexDocument,
            compressor);
        await backend.PutIfAbsentAsync(Format.RepositoryLayout.IndexName(Format.RepositoryLayout.ContentId(index)), index, Ct);

        var structural = await repository.VerifyAsync(new VerifyRequest(), Ct);
        var data = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);

        Assert.True(structural.IsIntact);
        Assert.Equal(Format.RepositoryLayout.PackName(packId), Assert.Single(data.Problems).Subject);
    }

    [Fact]
    public async Task Read_data_subset_reads_only_that_share_of_the_packs()
    {
        using var temp = new TempDirectory();
        var (repository, _, _) = await TwoSnapshotsAsync(temp);

        var result = await repository.VerifyAsync(new VerifyRequest { ReadData = true, ReadDataSubset = 0.25 }, Ct);

        Assert.True(result.IsIntact);
        Assert.True(result.Summary.Packs >= 4);
        Assert.Equal((int)Math.Ceiling(result.Summary.Packs * 0.25), result.Summary.PacksDataRead);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.5)]
    public async Task A_subset_outside_0_to_1_is_refused(double subset)
    {
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => repository.VerifyAsync(new VerifyRequest { ReadData = true, ReadDataSubset = subset }, Ct));
    }

    [Fact]
    public async Task Verify_never_writes_or_deletes_even_on_a_damaged_repository()
    {
        using var temp = new TempDirectory();
        var (_, backend, _) = await TwoSnapshotsAsync(temp);
        await FlipByteAsync(backend, await LargestPackAsync(backend), position: 20);
        await backend.DeleteAsync((await backend.ListAsync("index/", Ct).ToListAsync(Ct))[0], Ct);
        var repository = await Repository.OpenAsync(new ReadOnlyBackend(backend), Credential.FromPassword("pw"), Ct);

        var result = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);

        Assert.False(result.IsIntact);
    }

    private static async Task<string> LargestPackAsync(InMemoryStorageBackend backend)
    {
        var packs = new List<(string Name, int Length)>();
        foreach (var name in await backend.ListAsync("data/", Ct).ToListAsync(Ct))
        {
            packs.Add((name, (await backend.GetAsync(name, Ct)).Length));
        }

        return packs.MaxBy(p => p.Length).Name;
    }

    /// <summary>For each pack, a position in the middle of each of its blobs, from the repository's index.</summary>
    private static async Task<Dictionary<string, int[]>> BlobMiddlesByPackAsync(Repository repository)
    {
        using var compressor = new Compression.ZstdCompressor(3);
        var index = await Packs.RepositoryIndex.LoadAsync(repository.Backend, repository.Keys, compressor, Ct);
        return index.Packs.ToDictionary(
            pack => Format.RepositoryLayout.PackName(pack.Key),
            pack => pack.Value.Select(blob => checked((int)(blob.Offset + (blob.Length / 2)))).ToArray());
    }

    private static async Task FlipByteAsync(InMemoryStorageBackend backend, string name, int position)
    {
        var bytes = await backend.GetAsync(name, Ct);
        bytes[position] ^= 0x40;
        await backend.DeleteAsync(name, Ct);
        await backend.PutIfAbsentAsync(name, bytes, Ct);
    }

    /// <summary>An independent copy of the repository, so each tamper starts from the intact state.</summary>
    private static async Task<(InMemoryStorageBackend Copy, Repository Repository)> CopyAsync(InMemoryStorageBackend backend)
    {
        var copy = new InMemoryStorageBackend();
        foreach (var name in await backend.ListAsync("", Ct).ToListAsync(Ct))
        {
            await copy.PutIfAbsentAsync(name, await backend.GetAsync(name, Ct), Ct);
        }

        return (copy, await Repository.OpenAsync(copy, Credential.FromPassword("pw"), Ct));
    }

    /// <summary>Fails the test on any write or delete.</summary>
    private sealed class ReadOnlyBackend(IStorageBackend inner) : IStorageBackend
    {
        public Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException($"Verify wrote '{name}'.");

        public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default) => inner.GetAsync(name, cancellationToken);

        public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default) =>
            inner.GetRangeAsync(name, offset, length, cancellationToken);

        public IAsyncEnumerable<string> ListAsync(string prefix, CancellationToken cancellationToken = default) => inner.ListAsync(prefix, cancellationToken);

        public Task DeleteAsync(string name, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException($"Verify deleted '{name}'.");
    }

    /// <summary>Two snapshots of a folder with several files spread over many small packs.</summary>
    private static async Task<(Repository Repository, InMemoryStorageBackend Backend, BackupResult[] Backups)> TwoSnapshotsAsync(TempDirectory temp)
    {
        var source = temp.Combine("docs");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        await File.WriteAllBytesAsync(Path.Combine(source, "a.bin"), TestData.Random(20_000, seed: 1), Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "sub", "b.bin"), TestData.Random(20_000, seed: 2), Ct);
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        var first = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "c.bin"), TestData.Random(20_000, seed: 3), Ct);
        var second = await repository.BackupAsync(new BackupRequest([source]), Ct);
        return (repository, backend, [first, second]);
    }
}
