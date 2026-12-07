using System.Security.Principal;
using System.Text.RegularExpressions;

using Grpc.Core;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Index;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>The index cache tests run with no other test of this assembly at the same time.</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class IndexCacheRunsAlone;

/// <summary>
/// The index cache behind <c>Snapshots.Browse</c> (ADR 0012): a browse equals reading the repository directly, whether
/// it is served from the cache or (while a snapshot is not indexed yet) from the repository, after backups, forget,
/// prune, reattaching and a lost or damaged cache; it never widens what a caller may see; it pages; and it flags the
/// files that changed since the previous snapshot.
/// <para>
/// Runs alone: indexing a folder of 100,000 entries competes for the disk with every other service test, and on the CI
/// runners' slow disks it then misses its patience.
/// </para>
/// </summary>
[Collection(typeof(IndexCacheRunsAlone))]
public sealed partial class IndexCacheTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string RepositoryPath => _temp.Combine("repo");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Browse_from_the_cache_equals_reading_the_repository_after_a_backup()
    {
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        var id = await BackUpAsync(service, source);

        var top = await IndexedBrowseAsync(service, id);
        var all = await IndexedBrowseAsync(service, id, recursive: true);
        var sub = await IndexedBrowseAsync(service, id, path: @"Documents\sub");
        var file = await IndexedBrowseAsync(service, id, path: @"documents\A.TXT");

        Assert.Equal(await ListAsync(id), Shape(top));
        Assert.Equal(await ListAsync(id, recursive: true), Shape(all));
        Assert.Equal(await ListAsync(id, @"Documents\sub"), Shape(sub));
        Assert.Equal(await ListAsync(id, @"documents\A.TXT"), Shape(file));
        Assert.Equal(id, all.SnapshotId);
        Assert.Equal(string.Empty, all.NextCursor);
    }

    [Fact]
    public async Task A_browse_served_from_the_cache_reads_no_tree_from_the_repository()
    {
        await using var service = await StartAsync();
        var id = await BackUpAsync(service, CreateSource("Documents"));
        var expected = await ListAsync(id, recursive: true);
        await IndexedBrowseAsync(service, id);

        // Without its packs the repository can no longer list a tree; the cache still can.
        Directory.Delete(Path.Combine(RepositoryPath, "data"), recursive: true);
        var reply = await BrowseAsync(service, id, recursive: true);

        Assert.False(reply.IndexBuilding);
        Assert.Equal(expected, Shape(reply));
    }

    [Fact]
    public async Task A_snapshot_not_indexed_yet_is_read_from_the_repository_and_the_reply_says_the_index_is_building()
    {
        var gate = new ClosedIndexingGate();
        await using var service = await StartAsync(gate);
        var id = await BackUpAsync(service, CreateSource("Documents"));

        var building = await BrowseAsync(service, id, recursive: true);
        Assert.True(building.IndexBuilding);
        Assert.Equal(await ListAsync(id, recursive: true), Shape(building));

        gate.Open();
        Assert.Equal(await ListAsync(id, recursive: true), Shape(await IndexedBrowseAsync(service, id, recursive: true)));
    }

    [Fact]
    public async Task Browse_equals_the_repository_after_forget_and_prune()
    {
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        var first = await BackUpAsync(service, source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha, changed");
        File.Delete(Path.Combine(source, "sub", "b.txt"));
        var second = await BackUpAsync(service, source);
        await IndexedBrowseAsync(service, first);

        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("forget", "--repo", "laptop", "--keep-last", "1")).ExitCode);
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("prune", "--repo", "laptop", "--waste-threshold", "0")).ExitCode);

        Assert.Equal(await ListAsync(second, recursive: true), Shape(await IndexedBrowseAsync(service, second, recursive: true)));
        var forgotten = await Assert.ThrowsAsync<RpcException>(() => BrowseAsync(service, first));
        Assert.Equal(StatusCode.NotFound, forgotten.StatusCode);
    }

    [Fact]
    public async Task Snapshots_another_machine_added_are_indexed_when_the_service_starts()
    {
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        await BackUpAsync(service, source);
        await service.StopAsync();
        File.WriteAllText(Path.Combine(source, "c.txt"), "gamma");
        var planted = await PlantSnapshotAsync(source, Sid());

        await service.RestartAsync();

        Assert.Equal(await ListAsync(planted, recursive: true), Shape(await IndexedBrowseAsync(service, planted, recursive: true)));
    }

    [Fact]
    public async Task Browse_equals_the_repository_after_the_repository_is_removed_and_attached_again()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await StartAsync();
        var id = await BackUpAsync(service, CreateSource("Documents"));
        await IndexedBrowseAsync(service, id);

        await service.RepositoriesClient().RemoveAsync(new RemoveRepositoryRequest { Repository = "laptop" }, cancellationToken: Ct);
        await service.RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = RepositoryPath, Name = "laptop", Password = Password }, cancellationToken: Ct);

        Assert.Equal(await ListAsync(id, recursive: true), Shape(await IndexedBrowseAsync(service, id, recursive: true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_or_corrupted_cache_is_rebuilt_when_the_service_starts(bool corrupt)
    {
        await using var service = await StartAsync();
        var id = await BackUpAsync(service, CreateSource("Documents"));
        await IndexedBrowseAsync(service, id);
        await service.StopAsync();

        var cache = Path.Combine(service.DataDirectory, "index.db");
        foreach (var file in Directory.GetFiles(service.DataDirectory, "index.db*"))
        {
            File.Delete(file);
        }

        if (corrupt)
        {
            File.WriteAllBytes(cache, [.. Enumerable.Range(0, 64 * 1024).Select(i => (byte)(i * 31))]);
        }

        await service.RestartAsync();

        Assert.Equal(await ListAsync(id, recursive: true), Shape(await IndexedBrowseAsync(service, id, recursive: true)));
    }

    [Fact]
    public async Task A_cache_that_fails_while_the_service_runs_is_rebuilt_without_a_restart()
    {
        await using var service = await StartAsync();
        var id = await BackUpAsync(service, CreateSource("Documents"));
        await IndexedBrowseAsync(service, id);
        var expected = await ListAsync(id, recursive: true);

        // Damaged behind the service's back: reading the cache now fails.
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(service.DataDirectory, "index.db"), Pooling = false }.ToString()))
        {
            connection.Open();
            using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TABLE Entries";
            drop.ExecuteNonQuery();
        }

        // Never wrong, only slower while it fails; then served from the rebuilt cache again.
        var bypassed = await BrowseAsync(service, id, recursive: true);
        Assert.Equal(expected, Shape(bypassed));
        Assert.True(bypassed.IndexBuilding);
        Assert.Equal(expected, Shape(await IndexedBrowseAsync(service, id, recursive: true)));
    }

    [Fact]
    public async Task A_standard_user_cannot_browse_another_accounts_or_an_unowned_snapshot_even_once_indexed()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        var mine = await BackUpAsync(service, source);
        var theirs = await PlantSnapshotAsync(source, OtherSid);
        var unowned = await PlantSnapshotAsync(source, ownerSid: null);

        // A browse of the caller's own snapshot asks for the repository to be indexed, which takes in the others too.
        await service.RestartAsync();
        await IndexedBrowseAsync(service, mine);

        var refusedTheirs = await Assert.ThrowsAsync<RpcException>(() => BrowseAsync(service, theirs));
        var refusedUnowned = await Assert.ThrowsAsync<RpcException>(() => BrowseAsync(service, unowned));
        var byPrefix = await Assert.ThrowsAsync<RpcException>(() => BrowseAsync(service, theirs[..12]));
        Assert.Equal(StatusCode.PermissionDenied, refusedTheirs.StatusCode);
        Assert.Equal(StatusCode.PermissionDenied, refusedUnowned.StatusCode);
        Assert.Equal(StatusCode.NotFound, byPrefix.StatusCode);
    }

    [Fact]
    public async Task An_administrator_browses_unowned_and_other_accounts_snapshots_from_the_cache()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        await BackUpAsync(service, source);
        var theirs = await PlantSnapshotAsync(source, OtherSid);
        var unowned = await PlantSnapshotAsync(source, ownerSid: null);

        Assert.Equal(await ListAsync(theirs, recursive: true), Shape(await IndexedBrowseAsync(service, theirs, recursive: true)));
        Assert.Equal(await ListAsync(unowned, recursive: true), Shape(await IndexedBrowseAsync(service, unowned, recursive: true)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Changed_flags_added_and_modified_files_but_not_unchanged_ones(bool indexed)
    {
        var gate = indexed ? null : new ClosedIndexingGate();
        await using var service = await StartAsync(gate);
        var source = CreateSource("Documents");
        var first = await BackUpAsync(service, source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha, changed");
        File.WriteAllText(Path.Combine(source, "sub", "new.txt"), "new");
        File.SetLastWriteTimeUtc(Path.Combine(source, "sub", "b.txt"), DateTime.UtcNow.AddDays(-3));
        var second = await BackUpAsync(service, source, "--force-reread");

        var reply = indexed ? await IndexedBrowseAsync(service, second, recursive: true) : await BrowseAsync(service, second, recursive: true);
        var firstReply = indexed ? await IndexedBrowseAsync(service, first, recursive: true) : await BrowseAsync(service, first, recursive: true);

        Assert.Equal(!indexed, reply.IndexBuilding);
        Assert.Equal(
            [
                ("Documents", false),
                (@"Documents\a.txt", true),
                (@"Documents\sub", false),
                (@"Documents\sub\b.txt", false),
                (@"Documents\sub\new.txt", true),
            ],
            reply.Entries.Select(e => (e.Path, e.Changed)));
        Assert.All(firstReply.Entries.Where(e => e.Type == SnapshotEntryType.File), e => Assert.True(e.Changed));
        Assert.Equal(
            [(@"Documents\sub\b.txt", false), (@"Documents\sub\new.txt", true)],
            (await BrowseAsync(service, second, @"Documents\sub")).Entries.Select(e => (e.Path, e.Changed)));
    }

    [Fact]
    public async Task A_folder_of_100000_entries_is_browsed_page_by_page_and_ls_pages_through_it()
    {
        await using var service = await StartAsync();
        var source = _temp.Combine("Big");
        Directory.CreateDirectory(source);
        // Names long enough that the whole folder in one reply would pass gRPC's 4 MiB message limit: ls must page.
        var names = Enumerable.Range(0, 100_000).Select(i => $"quarterly-report-draft-version-{i:D6}.txt").ToList();
        foreach (var name in names)
        {
            File.WriteAllBytes(Path.Combine(source, name), []);
        }

        var id = await BackUpAsync(service, source);
        // On the ARM64 CI runner indexing 100,000 entries sometimes takes over 2 minutes (#77).
        await IndexedBrowseAsync(service, id, patience: TimeSpan.FromMinutes(5));

        var paged = new List<string>();
        var cursor = string.Empty;
        var pages = 0;
        do
        {
            var page = await BrowseAsync(service, id, "Big", pageSize: 7_000, cursor: cursor);
            Assert.InRange(page.Entries.Count, 1, 7_000);
            paged.AddRange(page.Entries.Select(e => e.Path));
            cursor = page.NextCursor;
            pages++;
        }
        while (cursor.Length > 0);

        Assert.Equal(15, pages);
        Assert.Equal(names.Select(name => @"Big\" + name), paged);
        var ls = await service.Cli().RunAsync("ls", id[..8], "Big", "--repo", "laptop");
        Assert.Equal(ExitCode.Success, ls.ExitCode);
        Assert.Equal(100_000, ls.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task Recursive_pages_continue_depth_first_where_the_last_one_ended()
    {
        await using var service = await StartAsync();
        var id = await BackUpAsync(service, CreateSource("Documents"));
        var expected = await ListAsync(id, recursive: true);

        var paged = new List<SnapshotEntry>();
        var cursor = string.Empty;
        do
        {
            var page = await BrowseAsync(service, id, recursive: true, pageSize: 2, cursor: cursor);
            paged.AddRange(page.Entries);
            cursor = page.NextCursor;
        }
        while (cursor.Length > 0);

        Assert.Equal(expected, Shape(paged));
        var bad = await Assert.ThrowsAsync<RpcException>(() => BrowseAsync(service, id, cursor: "not a cursor"));
        Assert.Equal(StatusCode.InvalidArgument, bad.StatusCode);
    }

    private async Task<ServiceTestHost> StartAsync(IndexingGate? gate = null)
    {
        var service = await ServiceTestHost.StartAsync(services =>
        {
            ServiceTestHost.ReadLive(services);
            if (gate is not null)
            {
                services.RemoveAll<IndexingGate>();
                services.AddSingleton(gate);
            }
        });
        await service.RegisterRepositoryAsync(RepositoryPath, "laptop", Password);
        return service;
    }

    private static async Task<string> BackUpAsync(ServiceTestHost service, string source, params string[] options)
    {
        var result = await service.Cli().RunAsync(["backup", source, "--repo", "laptop", .. options]);
        Assert.Equal(ExitCode.Success, result.ExitCode);
        return SnapshotSaved().Match(result.Output).Groups[1].Value;
    }

    private static async Task<BrowseSnapshotReply> BrowseAsync(
        ServiceTestHost service, string snapshot, string path = "", bool recursive = false, uint pageSize = 0, string cursor = "") =>
        await service.SnapshotsClient().BrowseAsync(
            new BrowseSnapshotRequest { Repository = "laptop", Snapshot = snapshot, Path = path, Recursive = recursive, PageSize = pageSize, Cursor = cursor },
            cancellationToken: Ct);

    /// <summary>The browse once the snapshot is indexed: it is read again until the reply no longer says the index is building.</summary>
    private static async Task<BrowseSnapshotReply> IndexedBrowseAsync(
        ServiceTestHost service, string snapshot, string path = "", bool recursive = false, TimeSpan? patience = null)
    {
        var deadline = DateTime.UtcNow + (patience ?? TestPatience.ServiceAction);
        while (true)
        {
            var reply = await BrowseAsync(service, snapshot, path, recursive);
            if (!reply.IndexBuilding)
            {
                return reply;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Snapshot {snapshot[..8]} was not indexed in time.");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>The snapshot's listing as the repository itself gives it: the source of truth.</summary>
    private async Task<List<string>> ListAsync(string snapshot, string? path = null, bool recursive = false)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(RepositoryPath), Credential.FromPassword(Password), Ct);
        var listing = await repository.ListTreeAsync(new TreeListRequest(snapshot) { Path = path, Recursive = recursive }, Ct);
        return [.. listing.Entries.Select(e => $"{e.Path}|{e.Type}|{e.Size}|{e.Mtime?.UtcTicks}|{e.LinkTarget}")];
    }

    private static List<string> Shape(BrowseSnapshotReply reply) => Shape(reply.Entries);

    private static List<string> Shape(IEnumerable<SnapshotEntry> entries) =>
        [.. entries.Select(e => $"{e.Path}|{TypeOf(e.Type)}|{(e.HasSize ? e.Size : null)}|{e.Mtime?.ToDateTimeOffset().UtcTicks}|{(e.LinkTarget.Length > 0 ? e.LinkTarget : null)}")];

    private static TreeEntryType TypeOf(SnapshotEntryType type) => type switch
    {
        SnapshotEntryType.Dir => TreeEntryType.Dir,
        SnapshotEntryType.Symlink => TreeEntryType.Symlink,
        SnapshotEntryType.Junction => TreeEntryType.Junction,
        _ => TreeEntryType.File,
    };

    /// <summary>A snapshot of <paramref name="source"/> owned by <paramref name="ownerSid"/> (or unowned), written directly into the repository.</summary>
    private async Task<string> PlantSnapshotAsync(string source, string? ownerSid)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(RepositoryPath), Credential.FromPassword(Password), Ct);
        repository.FileSystem = Windows.WindowsFileSystemMetadata.Instance;
        var result = await repository.BackupAsync(new BackupRequest([source]) { OwnerSid = ownerSid, ForceReread = true }, Ct);
        return result.SnapshotId ?? throw new InvalidOperationException($"The planted backup ended {result.Outcome}: {result.Error}");
    }

    private static string Sid() => WindowsIdentity.GetCurrent().User!.Value;

    private string CreateSource(string name)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "beta");
        return source;
    }

    [GeneratedRegex("Snapshot ([0-9a-f]{64}) saved")]
    private static partial Regex SnapshotSaved();
}
