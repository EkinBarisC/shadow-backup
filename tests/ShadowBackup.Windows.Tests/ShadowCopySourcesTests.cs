using ShadowBackup.Storage;

using Vss.Net;

namespace ShadowBackup.Windows.Tests;

/// <summary>
/// Backups through <see cref="ShadowCopySources"/>: every source is read from one VSS shadow copy set taken for the run
/// and deleted when it ends, the snapshot records the original paths and <c>shadowCopy: true</c>, and without VSS the
/// run reads live files and completes with a warning naming the cause (ADR 0010). Taking a shadow copy needs an elevated
/// process, so each test runs in the role it describes and skips in the other.
/// </summary>
public sealed class ShadowCopySourcesTests : IDisposable
{
    private const string DevicePrefix = @"\\?\GLOBALROOT";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    /// <summary>A requester recording its sets in this test's folder, so orphan checks see only this test's sets.</summary>
    private VssRequester NewRequester() => new(new VssRequesterOptions { Name = "ShadowBackup.Tests", StateDirectory = _temp.Combine("vss-state") });

    private string Documents()
    {
        var source = _temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "report.txt"), "quarterly report");
        File.WriteAllText(Path.Combine(source, "sub", "notes.txt"), "notes");
        return source;
    }

    [Fact]
    public async Task Without_elevation_the_run_reads_live_files_and_completes_with_a_warning_naming_the_cause()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        var source = Documents();
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await ShadowCopySources.BackupAsync(repository, NewRequester(), new BackupRequest([source]), progress: null, Ct);
        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, _temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, backup.Outcome);
        var warning = Assert.Single(backup.Warnings);
        Assert.Null(warning.Path);
        Assert.StartsWith("Read the live files, not a shadow copy", warning.Message, StringComparison.Ordinal);
        Assert.Contains("elevated", warning.Message, StringComparison.Ordinal);
        var snapshot = Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct));
        Assert.False(snapshot.ShadowCopy);
        Assert.Equal(RunOutcome.CompletedWithWarnings, snapshot.Outcome);
        TestData.AssertSameTree(source, _temp.Combine("restored", "Documents"));
    }

    [Fact]
    public async Task A_file_held_open_exclusively_is_backed_up_from_the_shadow_copy_under_its_original_path()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var source = Documents();
        var locked = Path.Combine(source, "sub", "locked.db");
        File.WriteAllText(locked, "held open with no sharing");
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var paths = new List<string?>();
        BackupResult backup;
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            backup = await ShadowCopySources.BackupAsync(
                repository, NewRequester(), new BackupRequest([source]), new SyncProgress<BackupProgress>(p => paths.Add(p.CurrentPath)), Ct);
        }

        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, _temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Empty(backup.Warnings);
        var snapshot = Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct));
        Assert.True(snapshot.ShadowCopy);
        Assert.Equal([source], snapshot.Paths);
        Assert.All(paths, path => Assert.StartsWith(source, path!, StringComparison.OrdinalIgnoreCase));
        var listing = await repository.ListTreeAsync(new TreeListRequest(backup.SnapshotId!) { Recursive = true }, Ct);
        Assert.DoesNotContain(listing.Entries, entry => entry.Path.Contains(DevicePrefix, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("held open with no sharing", File.ReadAllText(_temp.Combine("restored", "Documents", "sub", "locked.db")));
        TestData.AssertSameTree(source, _temp.Combine("restored", "Documents"));
    }

    [Fact]
    public async Task Unchanged_files_are_not_read_again_from_the_next_runs_shadow_copy()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var source = Documents();
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var requester = NewRequester();
        var first = await ShadowCopySources.BackupAsync(repository, requester, new BackupRequest([source]), progress: null, Ct);

        var second = await ShadowCopySources.BackupAsync(repository, requester, new BackupRequest([source]), progress: null, Ct);

        Assert.True(first.Summary.BytesRead > 0);
        Assert.Equal(0, second.Summary.BytesRead);
        Assert.Equal(RunOutcome.Succeeded, second.Outcome);
    }

    [Fact]
    public async Task The_shadow_copy_is_deleted_when_the_run_ends_also_when_it_fails_or_is_cancelled()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var source = Documents();
        var requester = NewRequester();
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var failing = await TestRepository.OpenAsync(new FailingWritesBackend(repository.Backend), "pw", Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var succeeded = await ShadowCopySources.BackupAsync(repository, requester, new BackupRequest([source]), progress: null, Ct);
        var failed = await ShadowCopySources.BackupAsync(failing, requester, new BackupRequest([source]) { ForceReread = true }, progress: null, Ct);
        var cancelled = await ShadowCopySources.BackupAsync(
            repository, requester, new BackupRequest([source]) { ForceReread = true }, new SyncProgress<BackupProgress>(_ => cancel.Cancel()), cancel.Token);

        Assert.Equal(RunOutcome.Succeeded, succeeded.Outcome);
        Assert.Equal(RunOutcome.Failed, failed.Outcome);
        Assert.Equal(RunOutcome.Cancelled, cancelled.Outcome);
        Assert.Empty(await NewRequester().GetOrphanedSetsAsync(Ct));
        Assert.Empty(Directory.EnumerateFiles(_temp.Combine("vss-state"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_source_not_on_a_local_volume_is_read_live_with_a_warning_and_the_snapshot_is_not_marked_shadowCopy()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var local = Documents();
        var remoteFolder = _temp.Combine("Pictures");
        Directory.CreateDirectory(remoteFolder);
        File.WriteAllText(Path.Combine(remoteFolder, "cat.jpg"), "meow");
        var remote = LoopbackShare.UncPathOf(remoteFolder);
        Assert.SkipWhen(remote is null, LoopbackShare.SkipReason);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await ShadowCopySources.BackupAsync(repository, NewRequester(), new BackupRequest([local, remote!]), progress: null, Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, backup.Outcome);
        var warning = Assert.Single(backup.Warnings);
        Assert.Equal(remote, warning.Path);
        Assert.StartsWith("Read the live files, not a shadow copy", warning.Message, StringComparison.Ordinal);
        Assert.False(Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct)).ShadowCopy);
    }

    /// <summary>A destination that reads but refuses every write, so a backup Fails while its shadow copy is held.</summary>
    private sealed class FailingWritesBackend(IStorageBackend inner) : IStorageBackend
    {
        public Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
            throw new IOException("The destination refuses writes.");

        public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default) => inner.GetAsync(name, cancellationToken);

        public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default) =>
            inner.GetRangeAsync(name, offset, length, cancellationToken);

        public IAsyncEnumerable<string> ListAsync(string prefix, CancellationToken cancellationToken = default) => inner.ListAsync(prefix, cancellationToken);

        public Task DeleteAsync(string name, CancellationToken cancellationToken = default) => inner.DeleteAsync(name, cancellationToken);
    }
}
