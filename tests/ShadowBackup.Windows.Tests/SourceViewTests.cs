using ShadowBackup.Storage;

namespace ShadowBackup.Windows.Tests;

/// <summary>
/// <see cref="BackupRequest.SourceView"/>: the run reads each source from the path the view maps it to, but records
/// the original path everywhere a user or client can see it (snapshot paths, tree, warnings, progress). A plain copy
/// folder stands in for a shadow copy, so no VSS is needed.
/// </summary>
public sealed class SourceViewTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    /// <summary>The live <c>Documents</c> folder and a frozen copy of it in another folder, holding different content.</summary>
    private (string Live, string Copy) LiveAndCopy()
    {
        var live = _temp.Combine("live", "Documents");
        var copy = _temp.Combine("frozen-copy", "Documents-at-snapshot-time");
        Directory.CreateDirectory(Path.Combine(live, "sub"));
        Directory.CreateDirectory(Path.Combine(copy, "sub"));
        File.WriteAllText(Path.Combine(live, "report.txt"), "changed after the snapshot");
        File.WriteAllText(Path.Combine(copy, "report.txt"), "as it was");
        File.WriteAllText(Path.Combine(copy, "sub", "notes.txt"), "notes");
        return (live, copy);
    }

    private static BackupRequest Through(string live, string copy) =>
        new([live]) { SourceView = new Dictionary<string, string> { [live] = copy } };

    [Fact]
    public async Task Content_is_read_from_the_view_while_the_snapshot_records_the_original_paths()
    {
        var (live, copy) = LiveAndCopy();
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var paths = new List<string?>();

        var backup = await repository.BackupAsync(Through(live, copy), new SyncProgress<BackupProgress>(p => paths.Add(p.CurrentPath)), Ct);
        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, _temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        var snapshot = Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct));
        Assert.Equal([live], snapshot.Paths);
        Assert.False(snapshot.ShadowCopy);
        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
        TestData.AssertSameTree(copy, _temp.Combine("restored", "Documents"));
        Assert.NotEmpty(paths);
        Assert.All(paths, path => Assert.StartsWith(live, path!, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_snapshot_records_shadowCopy_when_the_request_says_every_source_was_read_from_one()
    {
        var (live, copy) = LiveAndCopy();
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        await repository.BackupAsync(Through(live, copy) with { ShadowCopy = true }, Ct);

        Assert.True(Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct)).ShadowCopy);
    }

    [Fact]
    public async Task Warnings_name_the_original_path_and_never_the_path_that_was_read()
    {
        var (live, copy) = LiveAndCopy();
        var locked = Path.Combine(copy, "sub", "locked.txt");
        File.WriteAllText(locked, "in use");
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        BackupResult backup;
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            backup = await repository.BackupAsync(Through(live, copy), Ct);
        }

        Assert.Equal(RunOutcome.CompletedWithWarnings, backup.Outcome);
        var warning = Assert.Single(backup.Warnings);
        Assert.Equal(Path.Combine(live, "sub", "locked.txt"), warning.Path);
        Assert.DoesNotContain(copy, warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("frozen-copy", warning.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Excludes_match_the_original_paths()
    {
        var (live, copy) = LiveAndCopy();
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(Through(live, copy) with { Excludes = [Path.Combine(live, "sub")] }, Ct);

        var listing = await repository.ListTreeAsync(new TreeListRequest(backup.SnapshotId!) { Recursive = true }, Ct);
        Assert.Equal(["Documents", @"Documents\report.txt"], listing.Entries.Select(entry => entry.Path).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Change_detection_reuses_unchanged_files_read_through_the_view()
    {
        var (live, copy) = LiveAndCopy();
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var first = await repository.BackupAsync(Through(live, copy), Ct);

        var second = await repository.BackupAsync(Through(live, copy), Ct);

        Assert.True(first.Summary.BytesRead > 0);
        Assert.Equal(0, second.Summary.BytesRead);
        Assert.Equal(first.Summary.Files, second.Summary.Files);
        Assert.Equal(first.SnapshotId, (await repository.ListSnapshotsAsync(cancellationToken: Ct)).Single(s => s.Id == second.SnapshotId).Parent);
    }

    [Fact]
    public async Task Sources_without_a_mapping_are_read_live()
    {
        var (live, copy) = LiveAndCopy();
        var other = _temp.Combine("live", "Pictures");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "cat.jpg"), "meow");
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(Through(live, copy) with { Sources = [live, other] }, Ct);
        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, _temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        TestData.AssertSameTree(copy, _temp.Combine("restored", "Documents"));
        TestData.AssertSameTree(other, _temp.Combine("restored", "Pictures"));
    }

    [Fact]
    public async Task Source_warnings_from_the_caller_are_recorded_and_make_the_run_complete_with_warnings()
    {
        var (live, _) = LiveAndCopy();
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var cause = new RunWarning(null, "Read live files instead of a shadow copy: VSS is unavailable.");

        var backup = await repository.BackupAsync(new BackupRequest([live]) { SourceWarnings = [cause] }, Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, backup.Outcome);
        Assert.Equal([cause], backup.Warnings);
        Assert.Equal(1, backup.Summary.Warnings);
        Assert.Equal(RunOutcome.CompletedWithWarnings, Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct)).Outcome);
    }

    [Fact]
    public async Task The_read_gate_sees_original_and_read_paths_and_a_refused_entry_is_skipped_with_its_reason()
    {
        var (live, copy) = LiveAndCopy();
        File.WriteAllText(Path.Combine(copy, "secret.txt"), "not yours");
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var seen = new List<SourceEntry>();

        var backup = await repository.BackupAsync(
            Through(live, copy) with
            {
                ReadGate = entry =>
                {
                    lock (seen)
                    {
                        seen.Add(entry);
                    }

                    return entry.Path.EndsWith("secret.txt", StringComparison.Ordinal) || entry.Path.EndsWith("sub", StringComparison.Ordinal)
                        ? new RunWarning(null, "You may not read this.")
                        : null;
                },
            },
            Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, backup.Outcome);
        Assert.Equal(
            [new RunWarning(Path.Combine(live, "secret.txt"), "You may not read this."), new RunWarning(Path.Combine(live, "sub"), "You may not read this.")],
            backup.Warnings.OrderBy(warning => warning.Path, StringComparer.Ordinal));
        var listing = await repository.ListTreeAsync(new TreeListRequest(backup.SnapshotId!) { Recursive = true }, Ct);
        Assert.Equal(["Documents", @"Documents\report.txt"], listing.Entries.Select(entry => entry.Path).Order(StringComparer.Ordinal));
        Assert.Contains(new SourceEntry(live, copy, IsFolder: true), seen);
        Assert.Contains(new SourceEntry(Path.Combine(live, "report.txt"), Path.Combine(copy, "report.txt"), IsFolder: false), seen);
        Assert.DoesNotContain(seen, entry => entry.Path.Contains("notes.txt", StringComparison.Ordinal));
    }
}
