using System.Security.Principal;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Index;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// <c>Snapshots.FileHistory</c>: every distinct version (by content) of one file across the snapshots the caller may
/// see, oldest first, each with the snapshots that hold it; the same whether served from the index cache or read from
/// the repository while it is still building.
/// </summary>
public sealed class FileHistoryTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string RepositoryPath => _temp.Combine("repo");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Each_content_is_one_version_and_a_return_to_earlier_content_joins_the_earlier_version()
    {
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        var file = Path.Combine(source, "report.txt");
        File.WriteAllText(file, "first draft");
        var first = await PlantSnapshotAsync(source, Sid());
        File.WriteAllText(file, "second draft, longer");
        var second = await PlantSnapshotAsync(source, Sid());
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        var third = await PlantSnapshotAsync(source, Sid());
        File.WriteAllText(file, "first draft");
        var fourth = await PlantSnapshotAsync(source, Sid());

        var history = await IndexedHistoryAsync(service, @"Documents\report.txt");

        Assert.Equal(
            [
                (11L, new[] { first, fourth }),
                (20L, new[] { second, third }),
            ],
            history.Versions.Select(v => (v.Size, v.Snapshots.Select(s => s.Id).ToArray())));
        Assert.NotEqual(history.Versions[0].Fingerprint, history.Versions[1].Fingerprint);
        Assert.All(history.Versions.SelectMany(v => v.Snapshots), s => Assert.Equal(@"Documents\report.txt", s.Path));
    }

    [Fact]
    public async Task Snapshots_without_the_file_are_left_out_and_the_path_matches_case_insensitively()
    {
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        var other = CreateSource("Pictures");
        var file = Path.Combine(source, "Report.txt");
        File.WriteAllText(file, "first draft");
        var first = await PlantSnapshotAsync(source, Sid());
        File.Delete(file);
        File.WriteAllText(Path.Combine(source, "other.txt"), "other");
        await PlantSnapshotAsync(source, Sid());
        Directory.CreateDirectory(file);
        await PlantSnapshotAsync(source, Sid());
        await PlantSnapshotAsync(other, Sid());
        Directory.Delete(file);
        File.WriteAllText(file, "first draft");
        var fifth = await PlantSnapshotAsync(source, Sid());

        var history = await IndexedHistoryAsync(service, @"documents/REPORT.TXT");

        var version = Assert.Single(history.Versions);
        Assert.Equal([first, fifth], version.Snapshots.Select(s => s.Id));
        Assert.All(version.Snapshots, s => Assert.Equal(@"Documents\Report.txt", s.Path));
        Assert.Empty((await IndexedHistoryAsync(service, @"Documents\missing.txt")).Versions);
        Assert.Empty((await IndexedHistoryAsync(service, "Documents")).Versions);
    }

    [Fact]
    public async Task Snapshots_not_indexed_yet_are_read_from_the_repository_with_the_same_result()
    {
        var gate = new ClosedIndexingGate();
        await using var service = await StartAsync(gate);
        var source = CreateSource("Documents");
        var file = Path.Combine(source, "report.txt");
        File.WriteAllText(file, "first draft");
        await PlantSnapshotAsync(source, Sid());
        File.WriteAllText(file, "second draft");
        await PlantSnapshotAsync(source, Sid());

        var building = await HistoryAsync(service, @"Documents\report.txt");
        gate.Open();
        var indexed = await IndexedHistoryAsync(service, @"Documents\report.txt");

        Assert.True(building.IndexBuilding);
        Assert.Equal(2, building.Versions.Count);
        Assert.Equal(indexed.Versions, building.Versions);
    }

    [Fact]
    public async Task A_standard_user_sees_only_versions_from_their_own_snapshots()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        var file = Path.Combine(source, "report.txt");
        File.WriteAllText(file, "mine");
        var mine = await PlantSnapshotAsync(source, Sid());
        File.WriteAllText(file, "theirs");
        await PlantSnapshotAsync(source, OtherSid);
        File.WriteAllText(file, "unowned");
        await PlantSnapshotAsync(source, ownerSid: null);

        var history = await IndexedHistoryAsync(service, @"Documents\report.txt");

        var version = Assert.Single(history.Versions);
        Assert.Equal(4, version.Size);
        Assert.Equal([mine], version.Snapshots.Select(s => s.Id));
    }

    [Fact]
    public async Task An_administrator_sees_versions_from_every_accounts_and_unowned_snapshots()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        var file = Path.Combine(source, "report.txt");
        File.WriteAllText(file, "mine");
        var mine = await PlantSnapshotAsync(source, Sid());
        File.WriteAllText(file, "theirs");
        var theirs = await PlantSnapshotAsync(source, OtherSid);
        File.WriteAllText(file, "unowned");
        var unowned = await PlantSnapshotAsync(source, ownerSid: null);

        var history = await IndexedHistoryAsync(service, @"Documents\report.txt");

        Assert.Equal([[mine], [theirs], [unowned]], history.Versions.Select(v => v.Snapshots.Select(s => s.Id).ToArray()));
    }

    /// <summary>
    /// Over a random backup history (contents changing, coming back, files deleted, replaced by folders, snapshots of
    /// other accounts and unowned ones), FileHistory, from the repository while indexing is held back and from the cache
    /// once indexed, equals a brute-force walk: list every snapshot's tree, restore it, and group by the restored bytes.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task FileHistory_agrees_with_a_brute_force_walk_of_the_repository(int seed)
    {
        var random = new Random(seed);
        var gate = new ClosedIndexingGate();
        await using var service = await StartAsync(gate);
        var source = CreateSource("Documents");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        string[] files = ["a.txt", "B.txt", @"sub\c.txt"];
        string[] contents = ["", "one", "two", "three, the longest"];
        string?[] owners = [Sid(), Sid(), Sid(), OtherSid, null];
        for (var step = 0; step < 7; step++)
        {
            foreach (var name in files)
            {
                var file = Path.Combine(source, name);
                switch (random.Next(6))
                {
                    case 0:
                        Remove(file);
                        break;
                    case 1:
                        Remove(file);
                        Directory.CreateDirectory(file);
                        break;
                    case 2:
                        if (File.Exists(file))
                        {
                            File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(random.Next(1000)));
                        }

                        break;
                    default:
                        Remove(file);
                        File.WriteAllText(file, contents[random.Next(contents.Length)]);
                        break;
                }
            }

            await PlantSnapshotAsync(source, owners[random.Next(owners.Length)]);
        }

        string[] queries = [@"Documents\a.txt", @"documents\b.TXT", @"Documents/sub/c.txt", @"Documents\sub"];
        var expected = new Dictionary<string, List<string>>();
        foreach (var query in queries)
        {
            expected[query] = await BruteForceHistoryAsync(query, Elevation.IsElevated);
            Assert.Equal(expected[query], Shape(await HistoryAsync(service, query)));
        }

        gate.Open();
        foreach (var query in queries)
        {
            Assert.Equal(expected[query], Shape(await IndexedHistoryAsync(service, query)));
        }

        static void Remove(string path)
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            File.Delete(path);
        }
    }

    /// <summary>One line per version: size, mtime, then each holding snapshot's ID and stored path.</summary>
    private static List<string> Shape(FileHistoryReply reply)
    {
        Assert.Equal(reply.Versions.Count, reply.Versions.Select(v => v.Fingerprint).Distinct().Count());
        return [.. reply.Versions.Select(v =>
            $"{v.Size}|{v.Mtime?.ToDateTimeOffset().UtcTicks}|{string.Join(",", v.Snapshots.Select(s => $"{s.Id}:{s.Path}:{s.Time.ToDateTimeOffset().UtcTicks}"))}")];
    }

    /// <summary>
    /// The history the slow way: every snapshot the caller may see, oldest first, listed in full by the repository; the
    /// file at the path (case-insensitively) restored and grouped with the earlier snapshots whose bytes are equal.
    /// </summary>
    private async Task<List<string>> BruteForceHistoryAsync(string query, bool administrator)
    {
        var wanted = query.Replace('/', '\\');
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(RepositoryPath), Credential.FromPassword(Password), Ct);
        var snapshots = (await repository.ListSnapshotsAsync(cancellationToken: Ct))
            .Where(s => administrator || string.Equals(s.OwnerSid, Sid(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.Time)
            .ThenBy(s => s.Id, StringComparer.Ordinal);
        var versions = new List<(string Bytes, TreeEntry First, List<string> Holders)>();
        foreach (var snapshot in snapshots)
        {
            var listing = await repository.ListTreeAsync(new TreeListRequest(snapshot.Id) { Recursive = true }, Ct);
            var entry = listing.Entries.SingleOrDefault(e => string.Equals(e.Path, wanted, StringComparison.OrdinalIgnoreCase));
            if (entry is not { Type: TreeEntryType.File })
            {
                continue;
            }

            var target = _temp.Combine("brute", Guid.NewGuid().ToString("N"));
            await repository.RestoreAsync(new RestoreRequest(snapshot.Id, target) { Paths = [entry.Path] }, Ct);
            var bytes = Convert.ToBase64String(File.ReadAllBytes(Path.Combine(target, entry.Path)));
            var holder = $"{snapshot.Id}:{entry.Path}:{snapshot.Time.UtcTicks}";
            if (versions.FindIndex(v => v.Bytes == bytes) is var index and >= 0)
            {
                versions[index].Holders.Add(holder);
            }
            else
            {
                versions.Add((bytes, entry, [holder]));
            }
        }

        return [.. versions.Select(v => $"{v.First.Size}|{v.First.Mtime?.UtcTicks}|{string.Join(",", v.Holders)}")];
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

    private static async Task<FileHistoryReply> HistoryAsync(ServiceTestHost service, string path) =>
        await service.SnapshotsClient().FileHistoryAsync(new FileHistoryRequest { Repository = "laptop", Path = path }, cancellationToken: Ct);

    /// <summary>The history once every visible snapshot is indexed: read again until the reply no longer says the index is building.</summary>
    private static async Task<FileHistoryReply> IndexedHistoryAsync(ServiceTestHost service, string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var reply = await HistoryAsync(service, path);
            if (!reply.IndexBuilding)
            {
                return reply;
            }

            Assert.True(DateTime.UtcNow < deadline, "The snapshots were not indexed in time.");
            await Task.Delay(50, Ct);
        }
    }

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
        Directory.CreateDirectory(source);
        return source;
    }
}
