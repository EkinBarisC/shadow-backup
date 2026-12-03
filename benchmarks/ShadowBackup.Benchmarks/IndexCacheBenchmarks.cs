using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;

using Microsoft.Extensions.Logging.Abstractions;

using ShadowBackup.Service.Index;

namespace ShadowBackup.Benchmarks;

/// <summary>
/// The index cache (ADR 0012) over a <see cref="SyntheticHistory"/>: indexing a first snapshot and later ones, and
/// browsing pages of a 100,000-entry folder with the <c>changed</c> comparison. For the figures at a million entries and
/// hundreds of snapshots, run the prototype (<see cref="IndexPrototype"/>).
/// </summary>
[SimpleJob(RunStrategy.Monitoring, RuntimeMoniker.Net10_0, launchCount: 1, warmupCount: 1, iterationCount: 5)]
[MemoryDiagnoser]
public class IndexCacheBenchmarks
{
    private const int Snapshots = 10;

    private SyntheticHistory _history = null!;
    private string _folder = "";
    private IndexStore _filled = null!;
    private IndexStore _fresh = null!;
    private string _bigFolder = "";

    [GlobalSetup]
    public void Setup()
    {
        // 40 x 40 folders of 100 files and the 100,000-entry folder: 260,000 entries per snapshot.
        _history = new SyntheticHistory(folders: 40, filesPerFolder: 100, snapshots: Snapshots, changes: 200);
        _folder = Path.Combine(Path.GetTempPath(), "shadow-backup-index-bench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _filled = IndexStore.Open(Path.Combine(_folder, "filled.db"), NullLogger.Instance);
        for (var s = 0; s < Snapshots; s++)
        {
            IndexAsync(_filled, s).GetAwaiter().GetResult();
        }

        using var reader = _filled.Read();
        var top = reader.Entries(reader.FindTree(_history.Roots[^1])!.Value, 0, 10);
        _bigFolder = top.Single(item => item.Name == "big").Subtree!;
    }

    [GlobalCleanup]
    public void Cleanup() => Directory.Delete(_folder, recursive: true);

    [IterationSetup(Targets = [nameof(IndexFirstSnapshot), nameof(IndexHistory)])]
    public void NewCache() => _fresh = IndexStore.Open(Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".db"), NullLogger.Instance);

    /// <summary>A first snapshot of 260,000 entries into an empty cache: every tree is new.</summary>
    [Benchmark]
    public Task IndexFirstSnapshot() => IndexAsync(_fresh, 0);

    /// <summary>All the snapshots into an empty cache: after the first, only the changed folders' trees are new.</summary>
    [Benchmark]
    public async Task IndexHistory()
    {
        for (var s = 0; s < Snapshots; s++)
        {
            await IndexAsync(_fresh, s);
        }
    }

    /// <summary>The first 1,000 entries of the 100,000-entry folder of the latest snapshot, compared with the one before.</summary>
    [Benchmark]
    public Task<int> BrowseFirstPage() => BrowseAsync("big", "");

    /// <summary>The last 1,000 entries of the same folder.</summary>
    [Benchmark]
    public Task<int> BrowseLastPage() => BrowseAsync("big", "99000");

    /// <summary>A folder of 100 files two levels down.</summary>
    [Benchmark]
    public Task<int> BrowseSmallFolder() => BrowseAsync(@"data\dir0007\sub0011", "");

    private async Task<int> BrowseAsync(string path, string cursor)
    {
        using var reader = _filled.Read();
        using var trees = new BrowseTrees(reader, _ => throw new InvalidOperationException("Every tree is cached."));
        return (await SnapshotBrowser.BrowseAsync(trees, _history.Roots[^1], _history.Roots[^2], path, recursive: false, 1000, cursor, CancellationToken.None)).Entries.Count;
    }

    private async Task IndexAsync(IndexStore store, int snapshot)
    {
        using var writer = store.BeginWrite();
        var root = await writer.IndexTreeAsync(_history.Roots[snapshot], _history.ReadAsync, CancellationToken.None);
        writer.AddSnapshot(Guid.Empty, IndexPrototype.Snapshot(snapshot, _history.Roots[snapshot]), root);
        writer.Commit();
    }
}
