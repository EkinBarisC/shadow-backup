using System.Diagnostics;
using System.Globalization;

using Microsoft.Extensions.Logging.Abstractions;

using ShadowBackup.Service.Index;

namespace ShadowBackup.Benchmarks;

/// <summary>
/// The index cache prototype (issue #51): fills a cache from a <see cref="SyntheticHistory"/> of about a million entries
/// and a few hundred snapshots and prints its size, indexing times and query times.
/// <c>dotnet run -c Release --project benchmarks/ShadowBackup.Benchmarks -- index-prototype [folders] [files] [snapshots] [changes]</c>.
/// </summary>
internal static class IndexPrototype
{
    public static async Task RunAsync(string[] args)
    {
        int Arg(int i, int fallback) => args.Length > i ? int.Parse(args[i], CultureInfo.InvariantCulture) : fallback;
        var (folders, files, snapshots, changes) = (Arg(0, 30), Arg(1, 1000), Arg(2, 300), Arg(3, 200));

        var clock = Stopwatch.StartNew();
        var history = new SyntheticHistory(folders, files, snapshots, changes);
        Console.WriteLine($"History: {folders * folders * files + SyntheticHistory.BigFolderSize:N0} entries per snapshot, {snapshots} snapshots, " +
            $"{changes} changed files each; {history.TreeCount:N0} distinct trees with {history.EntryCount:N0} entries (generated in {clock.Elapsed.TotalSeconds:F1} s)");

        var folder = Path.Combine(Path.GetTempPath(), "shadow-backup-index-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = IndexStore.Open(Path.Combine(folder, "index.db"), NullLogger.Instance);
            var repository = Guid.NewGuid();
            var first = await IndexAsync(store, history, repository, 0);
            Console.WriteLine($"First snapshot indexed in {first.TotalSeconds:F1} s");

            clock.Restart();
            var slowest = TimeSpan.Zero;
            for (var s = 1; s < snapshots; s++)
            {
                var one = await IndexAsync(store, history, repository, s);
                slowest = one > slowest ? one : slowest;
            }

            Console.WriteLine($"{snapshots - 1} later snapshots indexed in {clock.Elapsed.TotalSeconds:F1} s " +
                $"({clock.Elapsed.TotalMilliseconds / Math.Max(1, snapshots - 1):F0} ms each, slowest {slowest.TotalMilliseconds:F0} ms)");
            Console.WriteLine($"Cache size: {Size(store) / 1024.0 / 1024.0:F0} MiB");

            using (var reader = store.Read())
            {
                var big = reader.Find(reader.FindTree(history.Roots[^1])!.Value, "big")!;
                var bigTree = reader.FindTree(big.Subtree!)!.Value;
                Time("First page (1,000) of the 100,000-entry folder", () => reader.Entries(bigTree, 0, 1000));
                Time("Last page (1,000) of the 100,000-entry folder", () => reader.Entries(bigTree, SyntheticHistory.BigFolderSize - 1000, 1000));
                Time("1,000 lookups by name in the 100,000-entry folder", () =>
                {
                    for (var i = 0; i < 1000; i++)
                    {
                        reader.Find(bigTree, $"item{i * 97:D6}.bin");
                    }
                });
            }

            clock.Restart();
            using (var writer = store.BeginWrite())
            {
                foreach (var id in writer.SnapshotIds(repository).Order(StringComparer.Ordinal).Take(snapshots / 2))
                {
                    writer.RemoveSnapshot(repository, id);
                }

                writer.DeleteUnreferencedTrees();
                writer.Commit();
            }

            Console.WriteLine($"Dropping half the snapshots and deleting unreferenced trees: {clock.Elapsed.TotalSeconds:F1} s");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<TimeSpan> IndexAsync(IndexStore store, SyntheticHistory history, Guid repository, int snapshot)
    {
        var clock = Stopwatch.StartNew();
        using var writer = store.BeginWrite();
        var root = await writer.IndexTreeAsync(history.Roots[snapshot], history.ReadAsync, CancellationToken.None);
        writer.AddSnapshot(repository, Snapshot(snapshot, history.Roots[snapshot]), root);
        writer.Commit();
        return clock.Elapsed;
    }

    internal static SnapshotInfo Snapshot(int index, string root) => new(
        Convert.ToHexStringLower(BitConverter.GetBytes((long)index)).PadLeft(64, '0'),
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(index),
        null,
        "bench",
        null,
        [@"C:\data"],
        [],
        RunOutcome.Succeeded,
        new BackupSummary(0, 0, 0, 0, 0, TimeSpan.Zero))
    { Tree = root };

    private static long Size(IndexStore store) => Length(store.Path) + Length(store.Path + "-wal");

    private static long Length(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    private static void Time(string what, Action action)
    {
        action();
        var clock = Stopwatch.StartNew();
        const int Runs = 10;
        for (var i = 0; i < Runs; i++)
        {
            action();
        }

        Console.WriteLine($"{what}: {clock.Elapsed.TotalMilliseconds / Runs:F2} ms");
    }
}
