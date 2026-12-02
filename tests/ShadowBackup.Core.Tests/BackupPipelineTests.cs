using System.Runtime.CompilerServices;

using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>The staged, parallel backup pipeline: overlapping work, failure propagation and bounded memory.</summary>
public sealed class BackupPipelineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Packs_are_uploaded_concurrently_and_the_snapshot_restores_identically()
    {
        using var temp = new TempDirectory();
        var source = CreateManyFiles(temp, files: 40, size: 24 * 1024);
        var backend = new SlowPackBackend(new InMemoryStorageBackend(), TimeSpan.FromMilliseconds(30));
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.True(backend.MaxConcurrentPackPuts >= 2, $"At most {backend.MaxConcurrentPackPuts} pack upload(s) ran at once.");
        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);
        TestData.AssertSameTree(source, temp.Combine("restored", "source"));
        Assert.True((await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct)).IsIntact);
    }

    [Fact]
    public async Task A_failed_pack_upload_ends_the_whole_run_failed_with_that_error_and_leaves_no_snapshot()
    {
        using var temp = new TempDirectory();
        var source = CreateManyFiles(temp, files: 40, size: 24 * 1024);
        var backend = new RecordingBackend(new InMemoryStorageBackend());
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        var packs = 0;
        backend.FailPut = name => name.StartsWith("data/", StringComparison.Ordinal) && Interlocked.Increment(ref packs) == 5;

        var failed = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal(RunOutcome.Failed, failed.Outcome);
        Assert.Null(failed.SnapshotId);
        Assert.Contains("Simulated write failure", failed.Error, StringComparison.Ordinal);
        Assert.Empty(await backend.ListAsync("snapshots/", Ct).ToListAsync(Ct));
        backend.FailPut = _ => false;
        var retry = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await repository.RestoreAsync(new RestoreRequest(retry.SnapshotId!, temp.Combine("restored")), Ct);
        TestData.AssertSameTree(source, temp.Combine("restored", "source"));
    }

    [Fact]
    public async Task Duplicate_chunks_read_in_parallel_are_stored_once()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("source");
        Directory.CreateDirectory(source);
        var content = TestData.Random(64 * 1024, seed: 7);
        for (var i = 0; i < 16; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(source, $"copy{i}.bin"), content, Ct);
        }

        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal(16 * 64 * 1024, backup.Summary.BytesRead);
        Assert.InRange(backup.Summary.BytesAdded, 64 * 1024, 2 * 64 * 1024);
    }

    private static string CreateManyFiles(TempDirectory temp, int files, int size)
    {
        var source = temp.Combine("source");
        for (var i = 0; i < files; i++)
        {
            var folder = Path.Combine(source, $"dir{i % 5}", $"sub{i % 3}");
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, $"file{i}.bin"), TestData.Random(size, seed: i));
        }

        return source;
    }

    /// <summary>Delays pack writes and records how many ran at the same time.</summary>
    private sealed class SlowPackBackend(IStorageBackend inner, TimeSpan delay) : IStorageBackend
    {
        private int _running;
        private int _max;

        public int MaxConcurrentPackPuts => Volatile.Read(ref _max);

        public async Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
        {
            if (!name.StartsWith("data/", StringComparison.Ordinal))
            {
                return await inner.PutIfAbsentAsync(name, content, cancellationToken);
            }

            var running = Interlocked.Increment(ref _running);
            InterlockedMax(ref _max, running);
            try
            {
                await Task.Delay(delay, cancellationToken);
                return await inner.PutIfAbsentAsync(name, content, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }

        public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default) => inner.GetAsync(name, cancellationToken);

        public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default) =>
            inner.GetRangeAsync(name, offset, length, cancellationToken);

        public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var name in inner.ListAsync(prefix, cancellationToken))
            {
                yield return name;
            }
        }

        public Task DeleteAsync(string name, CancellationToken cancellationToken = default) => inner.DeleteAsync(name, cancellationToken);

        private static void InterlockedMax(ref int target, int value)
        {
            var current = Volatile.Read(ref target);
            while (value > current)
            {
                var seen = Interlocked.CompareExchange(ref target, value, current);
                if (seen == current)
                {
                    return;
                }

                current = seen;
            }
        }
    }
}
