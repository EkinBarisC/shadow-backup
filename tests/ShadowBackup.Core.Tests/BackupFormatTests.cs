using System.Security.Cryptography;

using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>Write ordering and naming of the objects a backup creates (docs/format.md §2, §8–§13).</summary>
public sealed class BackupFormatTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Packs_are_written_before_the_index_and_the_snapshot_is_written_last()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var backend = new RecordingBackend(new InMemoryStorageBackend());
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        backend.Puts.Clear();

        await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.StartsWith("snapshots/", backend.Puts[^1], StringComparison.Ordinal);
        var lastPack = backend.Puts.FindLastIndex(name => name.StartsWith("data/", StringComparison.Ordinal));
        var firstIndex = backend.Puts.FindIndex(name => name.StartsWith("index/", StringComparison.Ordinal));
        Assert.True(lastPack >= 1, "The backup should span several packs.");
        Assert.True(firstIndex > lastPack, "An index must only be written after the packs it describes.");
    }

    [Fact]
    public async Task Every_stored_object_is_named_after_the_SHA256_of_its_bytes()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);

        await repository.BackupAsync(new BackupRequest([source]), Ct);

        var names = await backend.ListAsync("", Ct).ToListAsync(Ct);
        Assert.Contains(names, name => name.StartsWith("index/", StringComparison.Ordinal));
        foreach (var name in names.Where(name => name.StartsWith("data/", StringComparison.Ordinal)
            || name.StartsWith("index/", StringComparison.Ordinal)
            || name.StartsWith("snapshots/", StringComparison.Ordinal)))
        {
            var id = Convert.ToHexStringLower(SHA256.HashData(await backend.GetAsync(name, Ct)));
            Assert.EndsWith("/" + id, name, StringComparison.Ordinal);
            if (name.StartsWith("data/", StringComparison.Ordinal))
            {
                Assert.Equal($"data/{id[..2]}/{id}", name);
            }
        }
    }

    [Fact]
    public async Task Every_pack_ends_with_an_encrypted_header_of_50_bytes_per_blob_and_its_length()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);

        await repository.BackupAsync(new BackupRequest([source]), Ct);

        foreach (var name in await backend.ListAsync("data/", Ct).ToListAsync(Ct))
        {
            var pack = await backend.GetAsync(name, Ct);
            var headerLength = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(pack.AsSpan(pack.Length - 4));
            Assert.InRange(headerLength, 12 + 16 + 50, pack.Length - 4);
            Assert.Equal(0, (headerLength - 12 - 16) % 50);
        }
    }

    [Fact]
    public async Task Stored_objects_do_not_reveal_file_contents_or_names()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("secret-folder-name");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "diary.txt"), string.Concat(Enumerable.Repeat("my secret diary ", 1000)), Ct);
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitAsync(backend, "pw", Ct);

        await repository.BackupAsync(new BackupRequest([source]), Ct);

        foreach (var name in await backend.ListAsync("", Ct).ToListAsync(Ct))
        {
            var stored = await backend.GetAsync(name, Ct);
            Assert.Equal(-1, stored.AsSpan().IndexOf("secret"u8));
            Assert.Equal(-1, stored.AsSpan().IndexOf("diary"u8));
        }
    }

    [Fact]
    public async Task A_backup_that_cannot_write_its_index_fails_and_leaves_no_snapshot()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var backend = new RecordingBackend(new InMemoryStorageBackend());
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        backend.FailPut = name => name.StartsWith("index/", StringComparison.Ordinal);

        var result = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Null(result.SnapshotId);
        Assert.Empty(await backend.ListAsync("snapshots/", Ct).ToListAsync(Ct));
    }

    [Fact]
    public async Task A_backup_interrupted_while_writing_packs_does_not_break_the_next_one()
    {
        using var temp = new TempDirectory();
        var source = await CreateSourceAsync(temp);
        var backend = new RecordingBackend(new InMemoryStorageBackend());
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        var packs = 0;
        backend.FailPut = name => name.StartsWith("data/", StringComparison.Ordinal) && ++packs == 3;
        Assert.Equal(RunOutcome.Failed, (await repository.BackupAsync(new BackupRequest([source]), Ct)).Outcome);
        backend.FailPut = _ => false;

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);

        TestData.AssertSameTree(source, temp.Combine("restored", "source"));
    }

    private static async Task<string> CreateSourceAsync(TempDirectory temp)
    {
        var source = temp.Combine("source");
        Directory.CreateDirectory(Path.Combine(source, "nested"));
        await File.WriteAllBytesAsync(Path.Combine(source, "a.bin"), TestData.Random(40_000, seed: 10), Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "nested", "b.bin"), TestData.Random(30_000, seed: 11), Ct);
        return source;
    }
}
