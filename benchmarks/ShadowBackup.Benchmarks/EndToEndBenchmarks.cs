using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;

using ShadowBackup.Crypto;
using ShadowBackup.Format;
using ShadowBackup.Runs;
using ShadowBackup.Storage;

namespace ShadowBackup.Benchmarks;

/// <summary>
/// Whole backups and restores of a generated data set (<see cref="DataSet"/>) through the public Repository API.
/// The repository lives in memory so storage speed does not dominate; sources and restore targets are real files.
/// Every backup goes to a fresh repository, so nothing is deduplicated against earlier iterations.
/// </summary>
[Config(typeof(Config))]
[ProcessedBytes(DataSet.Size)]
public class EndToEndBenchmarks
{
    private static readonly KdfParameters CheapKdf = new(MemoryKiB: 8 * 1024, Iterations: 1, Parallelism: 1);

    private string _root = "";
    private string _source = "";
    private Repository _backupRepository = null!;
    private Repository _restoreRepository = null!;
    private string _restoreSnapshot = "";
    private string _target = "";

    [GlobalSetup]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "shadow-backup-bench-" + Guid.NewGuid().ToString("N"));
        _source = Path.Combine(_root, "source");
        DataSet.Create(_source);
        _restoreRepository = NewRepository();
        _restoreSnapshot = _restoreRepository.BackupAsync(new BackupRequest([_source])).GetAwaiter().GetResult().SnapshotId
            ?? throw new InvalidOperationException("The setup backup saved no snapshot.");
    }

    [GlobalCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [IterationSetup(Targets = [nameof(Backup), nameof(BackupOneWorkerPerStage)])]
    public void NewBackupRepository() => _backupRepository = NewRepository();

    /// <summary>The default pipeline.</summary>
    [Benchmark(Baseline = true)]
    public Task<BackupResult> Backup() => _backupRepository.BackupAsync(new BackupRequest([_source]));

    /// <summary>The same stages with one worker each, to show what the parallelism buys.</summary>
    [Benchmark]
    public Task<BackupResult> BackupOneWorkerPerStage()
    {
        _backupRepository.BackupPipeline = _backupRepository.BackupPipeline with { Readers = 1, Hashers = 1, Sealers = 1, Uploaders = 1 };
        return _backupRepository.BackupAsync(new BackupRequest([_source]));
    }

    [IterationSetup(Target = nameof(Restore))]
    public void NewRestoreTarget() => _target = Path.Combine(_root, "restore-" + Guid.NewGuid().ToString("N"));

    [IterationCleanup(Target = nameof(Restore))]
    public void DeleteRestoreTarget() => Directory.Delete(_target, recursive: true);

    [Benchmark]
    public Task<RestoreResult> Restore() => _restoreRepository.RestoreAsync(new RestoreRequest(_restoreSnapshot, _target));

    private static Repository NewRepository() =>
        Repository.InitAsync(new InMemoryStorageBackend(), Credential.FromPassword("benchmark"), CheapKdf, RepositoryConfig.Default, CancellationToken.None)
            .GetAwaiter().GetResult();

    private sealed class Config : ManualConfig
    {
        public Config()
        {
            AddJob(Job.Default
                .WithStrategy(RunStrategy.Monitoring)
                .WithWarmupCount(1)
                .WithIterationCount(5)
                .WithLaunchCount(1)
                .WithInvocationCount(1)
                .WithUnrollFactor(1));
            AddColumn(new ThroughputColumn());
        }
    }
}

/// <summary>
/// 256 MiB in 1 538 files: one 96 MiB incompressible file, one 64 MiB text-like (compressible) file, and 1 536 files of
/// 64 KiB (alternating random and repetitive content) in 32 folders. Generated from a fixed seed.
/// </summary>
internal static class DataSet
{
    public const long Size = 256L * 1024 * 1024;

    public static void Create(string root)
    {
        var random = new Random(1);
        Directory.CreateDirectory(root);
        WriteFile(Path.Combine(root, "random.bin"), 96 * 1024 * 1024, buffer => random.NextBytes(buffer));
        var words = Enumerable.Range(0, 2000).Select(i => $"word{i * 7919 % 10007} ").Select(System.Text.Encoding.ASCII.GetBytes).ToArray();
        WriteFile(Path.Combine(root, "text.log"), 64 * 1024 * 1024, buffer =>
        {
            var position = 0;
            while (position < buffer.Length)
            {
                var word = words[random.Next(words.Length)];
                var length = Math.Min(word.Length, buffer.Length - position);
                word.AsSpan(0, length).CopyTo(buffer.AsSpan(position));
                position += length;
            }
        });

        var small = new byte[64 * 1024];
        for (var i = 0; i < 1536; i++)
        {
            var folder = Path.Combine(root, $"folder{i % 32:D2}");
            Directory.CreateDirectory(folder);
            if (i % 2 == 0)
            {
                random.NextBytes(small);
            }
            else
            {
                small.AsSpan().Fill((byte)i);
            }

            File.WriteAllBytes(Path.Combine(folder, $"file{i:D4}.dat"), small);
        }
    }

    private static void WriteFile(string path, int size, Action<byte[]> fill)
    {
        var buffer = new byte[4 * 1024 * 1024];
        using var stream = File.Create(path);
        for (var written = 0; written < size; written += buffer.Length)
        {
            fill(buffer);
            stream.Write(buffer);
        }
    }
}
