using ShadowBackup.Format;
using ShadowBackup.Locks;
using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class LockTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_backup_refuses_to_start_while_an_exclusive_lock_is_held()
    {
        using var temp = new TempDirectory();
        var source = await WriteSourceAsync(temp);
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitAsync(backend, "pw", Ct);
        await using var prune = await repository.LockAsync(exclusive: true, "prune", Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(() => repository.BackupAsync(new BackupRequest([source]), Ct));

        Assert.Equal(RepositoryError.Locked, error.Error);
        Assert.Contains("prune", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prune_refuses_to_start_while_a_backup_holds_a_shared_lock()
    {
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        await using var backup = await repository.LockAsync(exclusive: false, "backup", Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(() => repository.LockAsync(exclusive: true, "prune", Ct));

        Assert.Equal(RepositoryError.Locked, error.Error);
        Assert.Contains("backup", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_backups_into_the_same_repository_run_in_parallel()
    {
        using var temp = new TempDirectory();
        var first = await WriteSourceAsync(temp, "first");
        var second = await WriteSourceAsync(temp, "second");
        var backend = new InMemoryStorageBackend();
        var a = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        var b = await Repository.OpenAsync(backend, Credential.FromPassword("pw"), Ct);

        BackupResult[] results;
        await using (await a.LockAsync(exclusive: false, "backup", Ct))
        {
            // A backup still holding its shared lock does not stop others.
            results = await Task.WhenAll(a.BackupAsync(new BackupRequest([first]), Ct), b.BackupAsync(new BackupRequest([second]), Ct));
        }

        await a.RestoreAsync(new RestoreRequest(results[0].SnapshotId!, temp.Combine("r1")), Ct);
        await b.RestoreAsync(new RestoreRequest(results[1].SnapshotId!, temp.Combine("r2")), Ct);
        TestData.AssertSameTree(first, temp.Combine("r1", "first"));
        TestData.AssertSameTree(second, temp.Combine("r2", "second"));
        Assert.Empty(await a.ListLocksAsync(Ct));
    }

    [Fact]
    public async Task An_exclusive_lock_waits_for_shared_locks_to_be_released()
    {
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        repository.LockEnvironment = repository.LockEnvironment with { PollInterval = TimeSpan.FromMilliseconds(20) };
        repository.LockWaitTimeout = TimeSpan.FromSeconds(30);
        var backup = await repository.LockAsync(exclusive: false, "backup", Ct);

        var prune = repository.LockAsync(exclusive: true, "prune", Ct);
        await Task.Delay(100, Ct);
        Assert.False(prune.IsCompleted);
        await backup.DisposeAsync();
        await using var held = await prune;

        var info = Assert.Single(await repository.ListLocksAsync(Ct));
        Assert.True(info.Exclusive);
    }

    [Fact]
    public async Task A_shared_lock_gives_up_after_the_wait_timeout_while_an_exclusive_lock_is_held()
    {
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        repository.LockEnvironment = repository.LockEnvironment with { PollInterval = TimeSpan.FromMilliseconds(20) };
        repository.LockWaitTimeout = TimeSpan.FromMilliseconds(150);
        await using var prune = await repository.LockAsync(exclusive: true, "prune", Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(() => repository.LockAsync(exclusive: false, "backup", Ct));

        Assert.Equal(RepositoryError.Locked, error.Error);
    }

    [Fact]
    public async Task Locks_list_their_holder_and_are_released_after_the_operation()
    {
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        await using (await repository.LockAsync(exclusive: true, "prune", Ct))
        {
            var info = Assert.Single(await repository.ListLocksAsync(Ct));
            Assert.Equal(Environment.MachineName, info.Host);
            Assert.Equal(Environment.ProcessId, info.Pid);
            Assert.Equal("prune", info.Operation);
            Assert.True(info.Exclusive);
            Assert.False(info.IsStale);
            Assert.False(info.IsHolderGone);
        }

        Assert.Empty(await repository.ListLocksAsync(Ct));
    }

    [Fact]
    public async Task A_held_lock_is_refreshed_by_replacing_it()
    {
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        repository.LockEnvironment = repository.LockEnvironment with { RefreshInterval = TimeSpan.FromMilliseconds(30) };
        await using var held = await repository.LockAsync(exclusive: false, "backup", Ct);
        var original = Assert.Single(await repository.ListLocksAsync(Ct));

        IReadOnlyList<LockInfo> current;
        do
        {
            await Task.Delay(20, Ct);
            current = await repository.ListLocksAsync(Ct);
        }
        // A listing can come back empty when the lock it listed is replaced before it is read, so wait for one that saw
        // the replacement.
        while (current.Count == 0 || current.Any(l => l.Id == original.Id));

        // Mid-refresh, the next lock may already exist while the previous one is not yet deleted.
        Assert.All(current, l => Assert.True(l.Refreshed > original.Refreshed));
        Assert.All(current, l => Assert.Equal(original.Created, l.Created));
    }

    [Fact]
    public async Task A_failed_lock_refresh_is_logged_as_a_warning_and_retried()
    {
        var backend = new RecordingBackend(new InMemoryStorageBackend());
        var repository = await TestRepository.InitAsync(backend, "pw", Ct);
        var logger = new RecordingLogger();
        repository.Logger = logger;
        repository.LockEnvironment = repository.LockEnvironment with { RefreshInterval = TimeSpan.FromMilliseconds(20) };
        await using var held = await repository.LockAsync(exclusive: false, "backup", Ct);
        backend.FailPut = name => name.StartsWith(RepositoryLayout.LocksPrefix, StringComparison.Ordinal);

        while (logger.Count < 2)
        {
            await Task.Delay(10, Ct);
        }

        backend.FailPut = _ => false;
        var entry = logger.Entries[0];
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.Contains("Simulated write failure", entry.Message, StringComparison.Ordinal);
    }

    /// <summary>Keeps every log entry; thread-safe because the lock refreshes on a background task.</summary>
    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger
    {
        private readonly List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> _entries = [];

        public int Count
        {
            get
            {
                lock (_entries)
                {
                    return _entries.Count;
                }
            }
        }

        public IReadOnlyList<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_entries)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
            {
                _entries.Add((logLevel, formatter(state, exception) + " " + exception?.Message));
            }
        }
    }

    [Fact]
    public async Task A_stale_lock_of_a_dead_process_on_this_host_is_removed_automatically()
    {
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        await PlantAsync(repository, exclusive: true, host: Environment.MachineName, pid: DeadPid, age: TimeSpan.FromHours(1));

        await using var held = await repository.LockAsync(exclusive: false, "backup", Ct);

        var only = Assert.Single(await repository.ListLocksAsync(Ct));
        Assert.Equal("backup", only.Operation);
    }

    [Theory]
    [InlineData("OTHER-HOST", DeadPid, 60)]
    [InlineData(null, 0, 60)]
    [InlineData(null, DeadPid, 1)]
    public async Task Other_locks_are_never_removed_automatically(string? host, int pid, int ageMinutes)
    {
        // Another host; a live process on this host (this test's own); a dead process whose lock is not stale yet.
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        await PlantAsync(repository, exclusive: true, host ?? Environment.MachineName, pid == 0 ? Environment.ProcessId : pid, TimeSpan.FromMinutes(ageMinutes));

        var error = await Assert.ThrowsAsync<RepositoryException>(() => repository.LockAsync(exclusive: false, "backup", Ct));

        Assert.Equal(RepositoryError.Locked, error.Error);
        Assert.Single(await repository.ListLocksAsync(Ct));
    }

    [Fact]
    public async Task Listing_tells_stale_locks_apart()
    {
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        await PlantAsync(repository, exclusive: false, "OTHER-HOST", 4242, TimeSpan.FromHours(2));

        var info = Assert.Single(await repository.ListLocksAsync(Ct));

        Assert.Equal("OTHER-HOST", info.Host);
        Assert.Equal(4242, info.Pid);
        Assert.True(info.IsStale);
        Assert.False(info.IsHolderGone);
        Assert.False(info.IsRemovableAutomatically);
    }

    [Fact]
    public async Task A_stale_lock_is_removed_on_request()
    {
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        await PlantAsync(repository, exclusive: true, "OTHER-HOST", 4242, TimeSpan.FromHours(2));
        var stale = Assert.Single(await repository.ListLocksAsync(Ct));

        var removed = await repository.RemoveLockAsync(stale.Id[..8], cancellationToken: Ct);

        Assert.Equal(stale.Id, removed.Id);
        Assert.Empty(await repository.ListLocksAsync(Ct));
    }

    [Fact]
    public async Task A_lock_that_is_not_stale_is_removed_only_when_forced()
    {
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        await PlantAsync(repository, exclusive: true, "OTHER-HOST", 4242, TimeSpan.FromMinutes(1));
        var fresh = Assert.Single(await repository.ListLocksAsync(Ct));

        var refused = await Assert.ThrowsAsync<RepositoryException>(() => repository.RemoveLockAsync(fresh.Id, cancellationToken: Ct));
        Assert.Equal(RepositoryError.Locked, refused.Error);
        Assert.Single(await repository.ListLocksAsync(Ct));

        await repository.RemoveLockAsync(fresh.Id, force: true, Ct);
        Assert.Empty(await repository.ListLocksAsync(Ct));
    }

    [Fact]
    public async Task Removing_an_unknown_lock_fails()
    {
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(() => repository.RemoveLockAsync("abcdef", cancellationToken: Ct));

        Assert.Equal(RepositoryError.LockNotFound, error.Error);
    }

    /// <summary>A PID no process has (Windows PIDs are multiples of 4).</summary>
    private const int DeadPid = int.MaxValue;

    private static Task<string> PlantAsync(Repository repository, bool exclusive, string host, int pid, TimeSpan age)
    {
        var refreshed = DateTimeOffset.UtcNow - age;
        var document = new LockDocument(exclusive, host, pid, exclusive ? "prune" : "backup", refreshed, refreshed);
        return new LockManager(repository.Backend, repository.Keys, repository.LockEnvironment).WriteAsync(document, Ct);
    }

    private static async Task<string> WriteSourceAsync(TempDirectory temp, string name = "src")
    {
        var source = temp.Combine(name);
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(Path.Combine(source, "a.bin"), TestData.Random(5_000, seed: name.Length), Ct);
        return source;
    }
}
