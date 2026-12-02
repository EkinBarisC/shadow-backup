using ShadowBackup.Format;
using ShadowBackup.Runs;
using ShadowBackup.Storage;

using Xunit.Sdk;

namespace ShadowBackup.Tests;

/// <summary>
/// The crash-consistency suite (ADR 0018): injects a failure or a power cut at a random storage operation of backup,
/// forget, prune and password change, then checks that the repository verifies (structure and data), that every
/// snapshot it holds restores byte-for-byte (the last committed one always survives), that a repeat of the operation
/// finishes the job, and that prune removes whatever the interrupted run left behind.
/// <para>
/// The suite also runs through a <see cref="RetryingStorageBackend"/>, as the SMB backend does: a transient fault is then
/// ridden out and the run succeeds, and a power cut (a connection lost for good) still keeps every guarantee.
/// </para>
/// <para>
/// Deterministic per seed: the seed fixes the repository keys (so chunk boundaries and packs), the source data and the
/// faults. Set <c>SHADOW_BACKUP_FAULT_SEED</c> (comma-separated) to run other seeds; a failure names its seed.
/// </para>
/// </summary>
public sealed class CrashConsistencyTests
{
    public const string SeedVariable = "SHADOW_BACKUP_FAULT_SEED";

    private const int FaultsPerSeed = 10;

    private static readonly int[] DefaultSeeds = [1, 2, 3];

    private static readonly RetentionPolicy KeepLast1 = new()
    {
        KeepLast = 1,
        KeepHourly = 0,
        KeepDaily = 0,
        KeepWeekly = 0,
        KeepMonthly = 0,
        KeepYearly = 0,
    };

    public enum Operation
    {
        /// <summary>Backup with one worker per pipeline stage, so the order of storage operations is reproducible.</summary>
        Backup,

        /// <summary>Backup with the default parallel pipeline: concurrent uploads, order not reproducible.</summary>
        ParallelBackup,
        Forget,
        Prune,
        ChangePassword,
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<Operation, int> Cases()
    {
        var data = new TheoryData<Operation, int>();
        foreach (var operation in Enum.GetValues<Operation>())
        {
            foreach (var seed in Seeds())
            {
                data.Add(operation, seed);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public Task No_fault_at_any_point_damages_the_repository_or_its_committed_snapshots(Operation operation, int seed) =>
        RunFaultsAsync(operation, seed, retrying: false);

    [Theory]
    [MemberData(nameof(Cases))]
    public Task Through_the_retrying_wrapper_transient_faults_are_ridden_out_and_no_fault_damages_the_repository(Operation operation, int seed) =>
        RunFaultsAsync(operation, seed, retrying: true);

    private static async Task RunFaultsAsync(Operation operation, int seed, bool retrying)
    {
        using var temp = new TempDirectory();
        var scenario = await Scenario.BuildAsync(temp, operation, seed, retrying);
        var trace = await scenario.CleanTraceAsync();
        Assert.True(trace.Count(op => op.IsWrite) >= 2, $"only {trace.Count} operations");

        // Short operations (a password change) get every fault at every operation; longer ones random faults.
        var random = new Random(seed);
        var kinds = Enum.GetValues<FaultKind>();
        var faults = trace.Count * kinds.Length <= FaultsPerSeed * 2
            ? [.. Enumerable.Range(0, trace.Count).SelectMany(at => kinds.Select(kind => new Fault(at, kind)))]
            : Enumerable.Range(0, FaultsPerSeed).Select(_ => new Fault(random.Next(trace.Count), kinds[random.Next(kinds.Length)])).ToList();
        for (var i = 0; i < faults.Count; i++)
        {
            var fault = faults[i];
            try
            {
                await scenario.RunWithFaultAsync(fault);
            }
            catch (Exception ex)
            {
                throw new XunitException(
                    $"Crash-consistency failure{(retrying ? " (retrying)" : string.Empty)}: {operation}, seed {seed}, fault #{i}: {fault} ({trace[fault.At]} in a clean run). "
                    + $"Re-run with {SeedVariable}={seed}.",
                    ex);
            }
        }
    }

    [Fact]
    public async Task The_storage_operations_are_the_same_on_every_run_with_the_same_seed()
    {
        using var first = new TempDirectory();
        using var second = new TempDirectory();

        var one = await (await Scenario.BuildAsync(first, Operation.Backup, 7)).CleanTraceAsync();
        var two = await (await Scenario.BuildAsync(second, Operation.Backup, 7)).CleanTraceAsync();

        Assert.Equal(one.Select(op => op.Category), two.Select(op => op.Category));
        Assert.Contains(one, op => op.Category == "Put index");
    }

    [Fact]
    public async Task Every_fault_kind_is_injected_where_it_was_asked_for()
    {
        var backend = new FaultInjectingBackend(new InMemoryStorageBackend());
        backend.Arm(new Fault(1, FaultKind.Fail));
        await backend.PutIfAbsentAsync("a", new byte[] { 1 }, Ct);
        await Assert.ThrowsAsync<IOException>(() => backend.PutIfAbsentAsync("b", new byte[] { 2 }, Ct));
        await backend.PutIfAbsentAsync("c", new byte[] { 3 }, Ct);
        Assert.Equal(["a", "c"], await PruneTests.NamesAsync(backend.Inner));

        backend.Arm(new Fault(0, FaultKind.PowerLoss));
        await Assert.ThrowsAsync<IOException>(() => backend.PutIfAbsentAsync("d", new byte[] { 4 }, Ct));
        await Assert.ThrowsAsync<IOException>(() => backend.GetAsync("a", Ct));
        Assert.Equal(["a", "c"], await PruneTests.NamesAsync(backend.Inner));

        backend.Arm(new Fault(0, FaultKind.PowerLossAfterWrite));
        await Assert.ThrowsAsync<IOException>(() => backend.DeleteAsync("a", Ct));
        await Assert.ThrowsAsync<IOException>(() => backend.PutIfAbsentAsync("e", new byte[] { 5 }, Ct));
        Assert.Equal(["c"], await PruneTests.NamesAsync(backend.Inner));

        backend.Arm(new Fault(0, FaultKind.FailAfterWrite));
        await Assert.ThrowsAsync<IOException>(() => backend.PutIfAbsentAsync("f", new byte[] { 6 }, Ct));
        await backend.PutIfAbsentAsync("g", new byte[] { 7 }, Ct);
        Assert.Equal(["c", "f", "g"], await PruneTests.NamesAsync(backend.Inner));
    }

    private static IEnumerable<int> Seeds()
    {
        var configured = Environment.GetEnvironmentVariable(SeedVariable);
        return string.IsNullOrWhiteSpace(configured)
            ? DefaultSeeds
            : configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse);
    }

    /// <summary>
    /// A pristine repository with two snapshots (the second is the last committed one), the source as of each snapshot,
    /// and the operation under test. Every run works on a copy of the pristine repository.
    /// </summary>
    private sealed class Scenario
    {
        private readonly Dictionary<string, string> _expected = new(StringComparer.Ordinal);
        private readonly HashSet<string> _committed = new(StringComparer.Ordinal);
        private readonly InMemoryStorageBackend _pristine = new();
        private readonly TempDirectory _temp;
        private readonly Operation _operation;
        private readonly bool _retrying;
        private readonly string _source;
        private RecoveryKey _recoveryKey = null!;

        /// <summary>The source as of the backup under test: what a snapshot it (or a repeat of it) writes must hold.</summary>
        private string? _pending;

        private Scenario(TempDirectory temp, Operation operation, bool retrying)
        {
            _temp = temp;
            _operation = operation;
            _retrying = retrying;
            _source = temp.Combine("src");
        }

        private BackupPipelineOptions Pipeline => _operation == Operation.ParallelBackup
            ? BackupPipelineOptions.Default with { IndexEveryPacks = 2 }
            : BackupPipelineOptions.Default with { Readers = 1, Hashers = 1, Sealers = 1, Uploaders = 1, IndexEveryPacks = 2 };

        public static async Task<Scenario> BuildAsync(TempDirectory temp, Operation operation, int seed, bool retrying = false)
        {
            var scenario = new Scenario(temp, operation, retrying);
            await scenario.BuildAsync(new Random(seed));
            return scenario;
        }

        /// <summary>The storage operations of the operation under test on an undisturbed copy.</summary>
        public async Task<IReadOnlyList<StorageOperation>> CleanTraceAsync()
        {
            var backend = new FaultInjectingBackend(await CopyAsync(_pristine));
            var repository = await OpenAsync(Through(backend), "pw");
            backend.Arm(null);
            await RunAsync(repository);
            return backend.Trace;
        }

        public async Task RunWithFaultAsync(Fault fault)
        {
            var copy = await CopyAsync(_pristine);
            var backend = new FaultInjectingBackend(copy);
            var repository = await OpenAsync(Through(backend), "pw");
            backend.Arm(fault);
            if (_retrying && fault.Kind is FaultKind.Fail or FaultKind.FailAfterWrite)
            {
                // A transient fault is retried away: the run does not even notice.
                var outcome = await RunAsync(repository);
                Assert.True(backend.Fired);
                Assert.True(outcome is RunOutcome.Succeeded or RunOutcome.CompletedWithWarnings, $"the run ended {outcome}");
            }
            else
            {
                try
                {
                    await RunAsync(repository);
                }
                catch (Exception) when (backend.Fired)
                {
                }
            }

            // Restart: the crashed process is gone, and its locks are removed once stale.
            backend.Arm(null);
            await ResumeTests.RemoveLocksAsync(copy);
            await AssertIntactAsync(copy, afterRepeat: false);

            // Repeating the operation finishes the job, and prune then removes everything the interrupted run left.
            repository = await OpenAnyAsync(copy);
            await RunAsync(repository);
            await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);
            var verify = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);
            Assert.True(verify.IsIntact, string.Join(Environment.NewLine, verify.Problems));
            Assert.Equal(0, verify.Summary.UnreferencedPacks);
            await AssertIntactAsync(copy, afterRepeat: true);
        }

        private async Task BuildAsync(Random random)
        {
            Directory.CreateDirectory(Path.Combine(_source, "sub"));
            for (var i = 0; i < 6; i++)
            {
                await WriteFileAsync(random, $"f{i}.bin");
            }

            var masterSecret = new byte[32];
            random.NextBytes(masterSecret);
            var id = new byte[16];
            random.NextBytes(id);
            var repository = await Repository.InitAsync(
                _pristine, Credential.FromPassword("pw"), TestRepository.FastKdf, TestRepository.SmallConfig, new Guid(id), masterSecret, Ct);
            _recoveryKey = repository.InitialRecoveryKey!;
            repository.BackupPipeline = Pipeline;
            await CommitAsync(repository);

            await WriteFileAsync(random, "f0.bin");
            File.Delete(Path.Combine(_source, "f1.bin"));
            await WriteFileAsync(random, "f6.bin");
            await CommitAsync(repository);

            switch (_operation)
            {
                case Operation.Backup or Operation.ParallelBackup:
                    await WriteFileAsync(random, "f2.bin");
                    await WriteFileAsync(random, "f7.bin");
                    _pending = Copy("pending");
                    break;
                case Operation.Forget:
                    // Only the last committed snapshot must survive; the older one may or may not.
                    _committed.Clear();
                    break;
                case Operation.Prune:
                    _committed.Clear();
                    await repository.ForgetAsync(new ForgetRequest(KeepLast1), Ct);
                    break;
            }

            _committed.Add(_expected.Keys.Last());
        }

        private async Task CommitAsync(Repository repository)
        {
            var result = await repository.BackupAsync(new BackupRequest([_source]), Ct);
            _expected[result.SnapshotId!] = Copy(result.SnapshotId!);
            _committed.Add(result.SnapshotId!);
        }

        private async Task WriteFileAsync(Random random, string name)
        {
            var folder = name[1] % 2 == 0 ? Path.Combine(_source, "sub") : _source;
            await File.WriteAllBytesAsync(Path.Combine(folder, name), TestData.Random(random.Next(2_000, 30_000), random.Next()), Ct);
        }

        private string Copy(string name)
        {
            var target = _temp.Combine("expected", name, "src");
            foreach (var file in Directory.EnumerateFiles(_source, "*", SearchOption.AllDirectories))
            {
                var copy = Path.Combine(target, Path.GetRelativePath(_source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }

            Directory.CreateDirectory(Path.Combine(target, "sub"));
            return target;
        }

        /// <summary>The backend the engine sees: the fault injector, through the retrying wrapper when the suite asks for it.</summary>
        private IStorageBackend Through(FaultInjectingBackend backend) =>
            _retrying ? new RetryingStorageBackend(backend, ex => ex is IOException, new RetryPolicy(3, TimeSpan.Zero, TimeSpan.Zero)) : backend;

        private async Task<RunOutcome> RunAsync(Repository repository)
        {
            switch (_operation)
            {
                case Operation.Backup or Operation.ParallelBackup:
                    return (await repository.BackupAsync(new BackupRequest([_source]), Ct)).Outcome;
                case Operation.Forget:
                    return (await repository.ForgetAsync(new ForgetRequest(KeepLast1), Ct)).Outcome;
                case Operation.Prune:
                    return (await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct)).Outcome;
                case Operation.ChangePassword:
                    await repository.ChangePasswordAsync(Credential.FromPassword("pw2"), TestRepository.FastKdf, Ct);
                    return RunOutcome.Succeeded;
                default:
                    throw new ArgumentOutOfRangeException(nameof(repository));
            }
        }

        /// <summary>
        /// Some credential still opens the repository (the old or new password; the recovery key always), structural and
        /// data verify pass, the last committed snapshot is there, and every snapshot there restores byte-for-byte.
        /// </summary>
        private async Task AssertIntactAsync(IStorageBackend backend, bool afterRepeat)
        {
            var repository = await OpenAnyAsync(backend);
            if (_operation == Operation.ChangePassword && afterRepeat)
            {
                var error = await Assert.ThrowsAsync<RepositoryException>(() => Repository.OpenAsync(backend, Credential.FromPassword("pw"), Ct));
                Assert.Equal(RepositoryError.WrongCredential, error.Error);
            }

            await Repository.OpenAsync(backend, Credential.FromRecoveryKey(_recoveryKey), Ct);

            foreach (var readData in new[] { false, true })
            {
                var verify = await repository.VerifyAsync(new VerifyRequest { ReadData = readData }, Ct);
                Assert.True(verify.IsIntact, $"verify (read data: {readData}): " + string.Join(Environment.NewLine, verify.Problems));
            }

            var snapshots = (await repository.ListSnapshotsAsync(cancellationToken: Ct)).Select(snapshot => snapshot.Id).ToList();
            Assert.Subset(snapshots.ToHashSet(StringComparer.Ordinal), _committed);
            foreach (var id in snapshots)
            {
                // A snapshot we did not commit can only come from the backup under test (or its repeat).
                var expected = _expected.GetValueOrDefault(id) ?? _pending ?? throw new XunitException($"Unexpected snapshot {id}.");
                var target = _temp.Combine("restore", Guid.NewGuid().ToString("N"));
                var restore = await repository.RestoreAsync(new RestoreRequest(id, target), Ct);
                Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
                TestData.AssertSameTree(expected, Path.Combine(target, "src"));
            }
        }

        private async Task<Repository> OpenAsync(IStorageBackend backend, string password)
        {
            var repository = await Repository.OpenAsync(backend, Credential.FromPassword(password), Ct);
            repository.BackupPipeline = Pipeline;
            return repository;
        }

        /// <summary>Opens with the old password, else (only a password change may have replaced it) the new one.</summary>
        private async Task<Repository> OpenAnyAsync(IStorageBackend backend)
        {
            try
            {
                return await OpenAsync(backend, "pw");
            }
            catch (RepositoryException ex) when (ex.Error == RepositoryError.WrongCredential && _operation == Operation.ChangePassword)
            {
                return await OpenAsync(backend, "pw2");
            }
        }

        private static async Task<InMemoryStorageBackend> CopyAsync(InMemoryStorageBackend source)
        {
            var copy = new InMemoryStorageBackend();
            foreach (var name in await PruneTests.NamesAsync(source))
            {
                await copy.PutIfAbsentAsync(name, await source.GetAsync(name, Ct), Ct);
            }

            return copy;
        }
    }
}
