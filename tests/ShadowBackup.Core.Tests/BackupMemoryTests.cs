using System.Runtime.CompilerServices;

using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>Runs alone: it measures the process's managed heap, which other tests running at the same time would distort.</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class RunsAlone;

/// <summary>Backup memory stays bounded by the pipeline limits, not by the size of the input.</summary>
[Collection(typeof(RunsAlone))]
public sealed class BackupMemoryTests
{
    private const long InputSize = 1024L * 1024 * 1024;
    private const long MeasureEvery = 64L * 1024 * 1024;

    // Default pipeline: 64 MiB buffer budget + read buffers + open and finished 32 MiB packs, with room for GC slack.
    private const long AllowedGrowth = 256L * 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Backing_up_a_file_far_larger_than_the_memory_limit_keeps_the_live_heap_bounded()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("source");
        Directory.CreateDirectory(source);
        await WriteIncompressibleFileAsync(Path.Combine(source, "large.bin"), InputSize);
        var repository = await TestRepository.InitAsync(new PackDiscardingBackend(new InMemoryStorageBackend()), "pw", Ct);

        var baseline = GC.GetTotalMemory(forceFullCollection: true);
        long peak = 0;
        long nextMeasurement = 0;
        var progress = new SyncProgress<BackupProgress>(report =>
        {
            if (report.BytesRead >= nextMeasurement)
            {
                nextMeasurement += MeasureEvery;
                peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: true));
            }
        });

        var backup = await repository.BackupAsync(new BackupRequest([source]), progress, Ct);

        Assert.Equal(InputSize, backup.Summary.BytesRead);
        Assert.True(nextMeasurement >= InputSize, "Memory was not measured over the whole input.");
        var growth = peak - baseline;
        Assert.True(growth < AllowedGrowth, $"The live heap grew by {growth / (1024 * 1024)} MiB while backing up {InputSize / (1024 * 1024)} MiB.");
    }

    private static async Task WriteIncompressibleFileAsync(string path, long size)
    {
        var random = new Random(23);
        var buffer = new byte[4 * 1024 * 1024];
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.Asynchronous);
        await using (stream)
        {
            for (long written = 0; written < size; written += buffer.Length)
            {
                random.NextBytes(buffer);
                await stream.WriteAsync(buffer, Ct);
            }
        }
    }

    /// <summary>Calls back synchronously on the reporting thread.</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    /// <summary>
    /// Accepts packs slowly and without keeping them: the backend's own storage does not count as backup memory, and
    /// a slow upload makes the reading stages run ahead unless backpressure stops them.
    /// </summary>
    private sealed class PackDiscardingBackend(IStorageBackend inner) : IStorageBackend
    {
        public async Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
        {
            if (!name.StartsWith("data/", StringComparison.Ordinal))
            {
                return await inner.PutIfAbsentAsync(name, content, cancellationToken);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
            return true;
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
    }
}
