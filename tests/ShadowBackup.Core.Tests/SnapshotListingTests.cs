using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class SnapshotListingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Snapshots_are_listed_oldest_first_with_their_metadata()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var first = await repository.BackupAsync(new BackupRequest([source]) { Tags = ["daily"] }, Ct);
        var second = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var snapshots = await repository.ListSnapshotsAsync(cancellationToken: Ct);

        Assert.Equal([first.SnapshotId, second.SnapshotId], snapshots.Select(s => s.Id));
        var listed = snapshots[0];
        Assert.Equal(Environment.MachineName, listed.Host);
        Assert.Equal([source], listed.Paths);
        Assert.Equal(["daily"], listed.Tags);
        Assert.Null(listed.Plan);
        Assert.Equal(RunOutcome.Succeeded, listed.Outcome);
        Assert.Equal(first.Summary.BytesAdded, listed.Summary.BytesAdded);
        Assert.Equal(1, listed.Summary.Files);
        Assert.True(listed.Time <= snapshots[1].Time);
    }

    [Fact]
    public async Task The_plan_is_stored_with_the_snapshot()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var plan = new SnapshotPlan(Guid.NewGuid(), "Documents");

        await repository.BackupAsync(new BackupRequest([source]) { Plan = plan }, Ct);

        Assert.Equal(plan, (await repository.ListSnapshotsAsync(cancellationToken: Ct)).Single().Plan);
    }

    [Fact]
    public async Task The_owner_SID_is_stored_with_the_snapshot_and_left_out_without_one()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        await repository.BackupAsync(new BackupRequest([source]) { OwnerSid = "S-1-5-21-1-2-3-1001" }, Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);

        var snapshots = await repository.ListSnapshotsAsync(cancellationToken: Ct);
        Assert.Equal(["S-1-5-21-1-2-3-1001", null], snapshots.Select(s => s.OwnerSid));
    }

    [Fact]
    public async Task An_owner_filter_matches_only_that_owners_snapshots_and_never_unowned_ones()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var mine = await repository.BackupAsync(new BackupRequest([source]) { OwnerSid = "S-1-5-21-1-2-3-1001" }, Ct);
        await repository.BackupAsync(new BackupRequest([source]) { OwnerSid = "S-1-5-21-1-2-3-1002" }, Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);

        var listed = await repository.ListSnapshotsAsync(new SnapshotFilter { OwnerSid = "s-1-5-21-1-2-3-1001" }, Ct);

        Assert.Equal([mine.SnapshotId], listed.Select(s => s.Id));
    }

    [Fact]
    public async Task Snapshots_are_filtered_by_path_tag_and_plan()
    {
        using var temp = new TempDirectory();
        var documents = temp.Combine("Documents");
        var photos = temp.Combine("Photos");
        Directory.CreateDirectory(documents);
        Directory.CreateDirectory(photos);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var plan = new SnapshotPlan(Guid.NewGuid(), "Work");

        var docs = await repository.BackupAsync(new BackupRequest([documents]) { Tags = ["daily", "work"], Plan = plan }, Ct);
        var pics = await repository.BackupAsync(new BackupRequest([photos]) { Tags = ["daily"] }, Ct);
        var both = await repository.BackupAsync(new BackupRequest([documents, photos]), Ct);

        async Task<IEnumerable<string>> ListAsync(SnapshotFilter filter) =>
            (await repository.ListSnapshotsAsync(filter, Ct)).Select(s => s.Id);

        Assert.Equal([docs.SnapshotId, both.SnapshotId], await ListAsync(new SnapshotFilter { Paths = [documents + "\\"] }));
        Assert.Equal([both.SnapshotId], await ListAsync(new SnapshotFilter { Paths = [documents.ToUpperInvariant(), photos] }));
        Assert.Equal([docs.SnapshotId, pics.SnapshotId], await ListAsync(new SnapshotFilter { Tags = ["daily"] }));
        Assert.Equal([docs.SnapshotId], await ListAsync(new SnapshotFilter { Tags = ["daily", "work"] }));
        Assert.Equal([docs.SnapshotId], await ListAsync(new SnapshotFilter { Plan = "work" }));
        Assert.Equal([docs.SnapshotId], await ListAsync(new SnapshotFilter { Plan = plan.Id.ToString() }));
        Assert.Empty(await ListAsync(new SnapshotFilter { Plan = "Other" }));
        Assert.Equal(3, (await ListAsync(new SnapshotFilter())).Count());
    }

    [Fact]
    public async Task An_empty_repository_lists_no_snapshots()
    {
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        Assert.Empty(await repository.ListSnapshotsAsync(cancellationToken: Ct));
    }

    [Fact]
    public async Task The_top_level_of_a_snapshot_lists_one_entry_per_source()
    {
        using var temp = new TempDirectory();
        var tree = await BackUpSampleTreeAsync(temp);

        var listing = await tree.Repository.ListTreeAsync(new TreeListRequest(tree.SnapshotId[..10]), Ct);

        Assert.Equal(tree.SnapshotId, listing.SnapshotId);
        Assert.Equal([new TreeEntry("Documents", TreeEntryType.Dir, null, Directory.GetLastWriteTimeUtc(tree.Source))], listing.Entries);
    }

    [Fact]
    public async Task A_folder_lists_its_direct_children_with_sizes()
    {
        using var temp = new TempDirectory();
        var tree = await BackUpSampleTreeAsync(temp);

        var listing = await tree.Repository.ListTreeAsync(new TreeListRequest(tree.SnapshotId) { Path = "Documents" }, Ct);

        Assert.Equal(["Documents\\a.txt", "Documents\\sub"], listing.Entries.Select(e => e.Path));
        Assert.Equal(TreeEntryType.File, listing.Entries[0].Type);
        Assert.Equal(5, listing.Entries[0].Size);
        Assert.Equal(TreeEntryType.Dir, listing.Entries[1].Type);
        Assert.Null(listing.Entries[1].Size);
    }

    [Fact]
    public async Task Links_are_listed_as_links_with_their_targets()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("src");
        Directory.CreateDirectory(source);
        TestData.CreateJunction(Path.Combine(source, "Old"), temp.Path);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        var listing = await repository.ListTreeAsync(new TreeListRequest(backup.SnapshotId!) { Path = "src" }, Ct);

        var entry = Assert.Single(listing.Entries);
        Assert.Equal(TreeEntryType.Junction, entry.Type);
        Assert.Equal(temp.Path, entry.LinkTarget);
        Assert.Null(entry.Size);
    }

    [Fact]
    public async Task A_recursive_listing_walks_every_descendant_depth_first()
    {
        using var temp = new TempDirectory();
        var tree = await BackUpSampleTreeAsync(temp);

        var all = await tree.Repository.ListTreeAsync(new TreeListRequest(tree.SnapshotId) { Recursive = true }, Ct);
        var under = await tree.Repository.ListTreeAsync(new TreeListRequest(tree.SnapshotId) { Path = "/documents/SUB/", Recursive = true }, Ct);

        Assert.Equal(
            ["Documents", "Documents\\a.txt", "Documents\\sub", "Documents\\sub\\b.txt", "Documents\\sub\\deeper", "Documents\\sub\\deeper\\c.txt"],
            all.Entries.Select(e => e.Path));
        Assert.Equal(["Documents\\sub\\b.txt", "Documents\\sub\\deeper", "Documents\\sub\\deeper\\c.txt"], under.Entries.Select(e => e.Path));
    }

    [Fact]
    public async Task A_path_naming_a_file_lists_that_file()
    {
        using var temp = new TempDirectory();
        var tree = await BackUpSampleTreeAsync(temp);

        var listing = await tree.Repository.ListTreeAsync(new TreeListRequest(tree.SnapshotId) { Path = @"Documents\sub\b.txt" }, Ct);

        Assert.Equal([@"Documents\sub\b.txt"], listing.Entries.Select(e => e.Path));
    }

    [Theory]
    [InlineData("Missing")]
    [InlineData(@"Documents\nope")]
    [InlineData(@"Documents\a.txt\inside")]
    public async Task Listing_a_path_the_snapshot_lacks_fails_with_PathNotFound(string path)
    {
        using var temp = new TempDirectory();
        var tree = await BackUpSampleTreeAsync(temp);

        var ex = await Assert.ThrowsAsync<RepositoryException>(
            () => tree.Repository.ListTreeAsync(new TreeListRequest(tree.SnapshotId) { Path = path }, Ct));

        Assert.Equal(RepositoryError.PathNotFound, ex.Error);
        Assert.Contains(path, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Listing_an_unknown_snapshot_fails_with_SnapshotNotFound()
    {
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var ex = await Assert.ThrowsAsync<RepositoryException>(() => repository.ListTreeAsync(new TreeListRequest("abcd"), Ct));

        Assert.Equal(RepositoryError.SnapshotNotFound, ex.Error);
    }

    private static async Task<(Repository Repository, string SnapshotId, string Source)> BackUpSampleTreeAsync(TempDirectory temp)
    {
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "sub", "deeper"));
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "sub", "b.txt"), "beta", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "sub", "deeper", "c.txt"), "gamma", Ct);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        return (repository, backup.SnapshotId!, source);
    }
}
