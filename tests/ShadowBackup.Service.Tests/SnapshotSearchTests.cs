using System.Text.RegularExpressions;

using Google.Protobuf.WellKnownTypes;

using Grpc.Core;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.Contracts;
using ShadowBackup.Format;
using ShadowBackup.Service.Index;
using ShadowBackup.Snapshots;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// <c>Snapshots.Search</c>: names matching a substring or a wildcard pattern across the snapshots a caller may see,
/// grouped by path with the snapshots holding each, from the index cache or (for a snapshot not indexed yet) the
/// repository.
/// </summary>
public sealed partial class SnapshotSearchTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string RepositoryPath => _temp.Combine("repo");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task A_substring_finds_every_path_whose_name_holds_it_with_the_snapshots_that_hold_it()
    {
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        var first = await BackUpAsync(service, source);
        File.WriteAllText(Path.Combine(source, "sub", "Budget 2026.xlsx"), "numbers");
        var second = await BackUpAsync(service, source);

        var hits = await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "BUDGET" });

        Assert.Equal(
            [
                $@"Documents\budget.xlsx|{first},{second}",
                $@"Documents\sub\Budget 2026.xlsx|{second}",
            ],
            Shape(hits));
    }

    [Fact]
    public async Task A_pattern_with_wildcards_must_match_the_whole_name()
    {
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        File.WriteAllText(Path.Combine(source, "budget.xlsx.bak"), "old");
        File.WriteAllText(Path.Combine(source, "sub", "nates.txt"), "typo");
        await BackUpAsync(service, source);

        Assert.Equal(
            [@"Documents\budget.xlsx"],
            Paths(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "*.XLSX" })));
        Assert.Equal(
            [@"Documents\sub\nates.txt", @"Documents\sub\notes.txt"],
            Paths(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "n?tes.*" })));
        Assert.Equal(
            [@"Documents\budget.xlsx.bak"],
            Paths(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "b*.bak" })));
        // Too short for the trigram index: every name is checked.
        Assert.Equal(
            [@"Documents\budget.xlsx", @"Documents\budget.xlsx.bak"],
            Paths(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "dg" })));
        Assert.Equal(
            [@"Documents\budget.xlsx"],
            Paths(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "budget?xlsx" })));
        Assert.Empty(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "budget" + "?" }));
    }

    [Fact]
    public async Task The_turkish_dotted_and_dotless_i_match_in_either_case()
    {
        await using var service = await StartAsync();
        var source = _temp.Combine("Belgeler");
        Directory.CreateDirectory(source);
        foreach (var name in new[] { "İstanbul.docx", "ISTANBUL 2.docx", "ıstanbul 3.docx", "istanbul 4.docx", "Kırmızı.txt", "Mavi.txt" })
        {
            File.WriteAllText(Path.Combine(source, name), name);
        }

        await BackUpAsync(service, source);

        var expected = new[] { @"Belgeler\ISTANBUL 2.docx", @"Belgeler\istanbul 4.docx", @"Belgeler\İstanbul.docx", @"Belgeler\ıstanbul 3.docx" };
        Assert.Equal(expected, Paths(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "istanbul" })));
        Assert.Equal(expected, Paths(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "İSTANBUL" })));
        Assert.Equal(expected, Paths(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "ıstanbul*" })));
        Assert.Equal([@"Belgeler\Kırmızı.txt"], Paths(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "KIRMIZI" })));
        Assert.Equal([@"Belgeler\Kırmızı.txt"], Paths(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "kirmizi.txt" })));
        Assert.Equal([@"Belgeler\Mavi.txt"], Paths(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "MAVİ" })));
    }

    [Fact]
    public async Task Search_is_limited_to_a_repository_when_one_is_given()
    {
        await using var service = await StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo2"), "desktop", Password);
        var source = CreateSource("Documents");
        var onLaptop = await BackUpAsync(service, source);
        var onDesktop = await BackUpAsync(service, source, repository: "desktop");
        var desktopId = (await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories.Single(r => r.Name == "desktop").Id;

        var everywhere = await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "notes" });
        var desktop = await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "notes", Repository = "desktop" });

        Assert.Equal(
            new[] { $@"Documents\sub\notes.txt|{onLaptop}", $@"Documents\sub\notes.txt|{onDesktop}" }.Order(StringComparer.Ordinal),
            Shape(everywhere));
        Assert.Equal([$@"Documents\sub\notes.txt|{onDesktop}"], Shape(desktop));
        Assert.Equal(desktopId, Assert.Single(desktop).RepositoryId, ignoreCase: true);
        var unknown = await Assert.ThrowsAsync<RpcException>(() => SearchAsync(service, new SearchSnapshotsRequest { Pattern = "notes", Repository = "nowhere" }));
        Assert.Equal(StatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Search_is_limited_to_a_plan_a_folder_a_time_range_and_a_type()
    {
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        Directory.CreateDirectory(Path.Combine(source, "Notes"));
        File.WriteAllText(Path.Combine(source, "Notes", "todo.md"), "a folder named like the file");
        await service.PlansClient().CreateAsync(
            new CreatePlanRequest { Definition = new PlanDefinition { Name = "Docs", Repository = "laptop", Sources = { source } } }, cancellationToken: Ct);
        var november = await RedateAsync(await RunPlanAsync(service, "Docs"), new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero));
        var december = await RedateAsync(await BackUpAsync(service, source), new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var first = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        Task<List<SearchHit>> Search(Action<SearchSnapshotsRequest> filter)
        {
            var request = new SearchSnapshotsRequest { Pattern = "notes" };
            filter(request);
            return IndexedSearchAsync(service, request);
        }

        Assert.Equal(
            [$@"Documents\Notes|{november},{december}", $@"Documents\sub\notes.txt|{november},{december}"],
            Shape(await Search(_ => { })));
        Assert.Equal(
            [$@"Documents\Notes|{november}", $@"Documents\sub\notes.txt|{november}"],
            Shape(await Search(r => r.Plan = "docs")));
        Assert.Equal(
            [$@"Documents\sub\notes.txt|{november},{december}"],
            Shape(await Search(r => r.Folder = "documents/SUB")));
        Assert.Empty(await Search(r => r.Folder = "Documents\\su"));
        Assert.Equal(
            [$@"Documents\Notes|{december}", $@"Documents\sub\notes.txt|{december}"],
            Shape(await Search(r => r.From = Timestamp.FromDateTimeOffset(first))));
        Assert.Equal(
            [$@"Documents\Notes|{november}", $@"Documents\sub\notes.txt|{november}"],
            Shape(await Search(r => r.To = Timestamp.FromDateTimeOffset(first))));
        Assert.Equal([$@"Documents\Notes|{november},{december}"], Shape(await Search(r => r.Type = SnapshotEntryType.Dir)));
        Assert.Equal([$@"Documents\sub\notes.txt|{november},{december}"], Shape(await Search(r => r.Type = SnapshotEntryType.File)));
        Assert.Equal(SnapshotEntryType.Dir, (await Search(r => r.Type = SnapshotEntryType.Dir))[0].Type);
    }

    [Fact]
    public async Task A_standard_user_finds_nothing_in_another_accounts_or_an_unowned_snapshot_even_once_indexed()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        var mine = await BackUpAsync(service, source);
        File.WriteAllText(Path.Combine(source, "secret.txt"), "not yours");
        await PlantSnapshotAsync(source, OtherSid);
        await PlantSnapshotAsync(source, ownerSid: null);

        // The indexer takes in the newest snapshots first, so once the caller's own (the oldest) is indexed, all are.
        await service.RestartAsync();
        Assert.Equal([$@"Documents\sub\notes.txt|{mine}"], Shape(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "notes" })));
        Assert.Empty(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "secret" }));
        var everything = await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "*" });
        Assert.All(everything, hit => Assert.Equal([mine], hit.Occurrences.Select(o => o.SnapshotId)));
        Assert.DoesNotContain(everything, hit => hit.Path.EndsWith("secret.txt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_administrator_finds_names_in_every_accounts_and_unowned_snapshots()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        await BackUpAsync(service, source);
        File.WriteAllText(Path.Combine(source, "secret.txt"), "theirs");
        var theirs = await PlantSnapshotAsync(source, OtherSid);
        var unowned = await PlantSnapshotAsync(source, ownerSid: null);

        var hit = Assert.Single(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "secret" }));
        Assert.Equal(new[] { theirs, unowned }.Order(StringComparer.Ordinal), hit.Occurrences.Select(o => o.SnapshotId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_snapshot_not_indexed_yet_is_searched_in_the_repository_and_the_reply_says_the_index_is_building()
    {
        var gate = new ClosedIndexingGate();
        await using var service = await StartAsync(gate);
        var id = await BackUpAsync(service, CreateSource("Documents"));

        var building = await SearchAsync(service, new SearchSnapshotsRequest { Pattern = "*.txt" });

        Assert.All(building, reply => Assert.True(reply.IndexBuilding));
        Assert.Equal([$@"Documents\sub\notes.txt|{id}"], Shape(building.SelectMany(r => r.Hits)));
        gate.Open();
        Assert.Equal([$@"Documents\sub\notes.txt|{id}"], Shape(await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "*.txt" })));
    }

    [Fact]
    public async Task A_path_in_indexed_and_not_yet_indexed_snapshots_is_one_hit()
    {
        var gate = new SwitchableIndexingGate();
        await using var service = await StartAsync(gate);
        var source = CreateSource("Documents");
        var indexed = await BackUpAsync(service, source);
        await IndexedSearchAsync(service, new SearchSnapshotsRequest { Pattern = "notes" });
        gate.Close();
        File.WriteAllText(Path.Combine(source, "sub", "notes 2.txt"), "new");
        var building = await BackUpAsync(service, source);

        var replies = await SearchAsync(service, new SearchSnapshotsRequest { Pattern = "NOTES" });

        Assert.True(replies[0].IndexBuilding);
        Assert.Equal(
            [$@"Documents\sub\notes 2.txt|{building}", $@"Documents\sub\notes.txt|{indexed},{building}"],
            Shape(replies.SelectMany(r => r.Hits)));
        gate.Open();
    }

    [Fact]
    public async Task An_empty_pattern_is_refused()
    {
        await using var service = await StartAsync();

        var refused = await Assert.ThrowsAsync<RpcException>(() => SearchAsync(service, new SearchSnapshotsRequest { Pattern = string.Empty }));

        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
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

    private static async Task<string> BackUpAsync(ServiceTestHost service, string source, string repository = "laptop")
    {
        var result = await service.Cli().RunAsync("backup", source, "--repo", repository);
        Assert.Equal(ExitCode.Success, result.ExitCode);
        return SnapshotSaved().Match(result.Output).Groups[1].Value;
    }

    private static async Task<string> RunPlanAsync(ServiceTestHost service, string plan)
    {
        using var call = service.PlansClient().Run(new RunPlanRequest { Plan = plan }, cancellationToken: Ct);
        RunInfo? ended = null;
        await foreach (var e in call.ResponseStream.ReadAllAsync(Ct))
        {
            if (e.EventCase == RunEvent.EventOneofCase.Ended)
            {
                ended = e.Ended;
            }
        }

        Assert.True(ended is { SnapshotId.Length: > 0 }, $"The plan's run ended {ended?.Status}: {ended?.Error}");
        return ended!.SnapshotId;
    }

    /// <summary>Replaces snapshot <paramref name="id"/> with a copy taken at <paramref name="time"/>; the copy's ID.</summary>
    private async Task<string> RedateAsync(string id, DateTimeOffset time)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(RepositoryPath), Credential.FromPassword(Password), Ct);
        var store = new SnapshotStore(repository.Backend, repository.Keys);
        var copy = await store.WriteAsync(await store.ReadAsync(id, Ct) with { Time = time }, Ct);
        await repository.Backend.DeleteAsync(RepositoryLayout.SnapshotName(id), Ct);
        return copy;
    }

    /// <summary>A snapshot of <paramref name="source"/> owned by <paramref name="ownerSid"/> (or unowned), written directly into the repository.</summary>
    private async Task<string> PlantSnapshotAsync(string source, string? ownerSid)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(RepositoryPath), Credential.FromPassword(Password), Ct);
        repository.FileSystem = Windows.WindowsFileSystemMetadata.Instance;
        var result = await repository.BackupAsync(new BackupRequest([source]) { OwnerSid = ownerSid, ForceReread = true }, Ct);
        return result.SnapshotId ?? throw new InvalidOperationException($"The planted backup ended {result.Outcome}: {result.Error}");
    }

    private static List<string> Paths(IEnumerable<SearchHit> hits) => [.. hits.Select(h => h.Path).Order(StringComparer.Ordinal)];

    /// <summary>Every reply of one search.</summary>
    private static async Task<List<SearchSnapshotsReply>> SearchAsync(ServiceTestHost service, SearchSnapshotsRequest request)
    {
        using var call = service.SnapshotsClient().Search(request, cancellationToken: Ct);
        var replies = new List<SearchSnapshotsReply>();
        await foreach (var reply in call.ResponseStream.ReadAllAsync(Ct))
        {
            replies.Add(reply);
        }

        return replies;
    }

    /// <summary>The hits of a search once every snapshot is indexed: searched again until no reply says the index is building.</summary>
    private static async Task<List<SearchHit>> IndexedSearchAsync(ServiceTestHost service, SearchSnapshotsRequest request)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var replies = await SearchAsync(service, request);
            if (!replies.Any(r => r.IndexBuilding))
            {
                return [.. replies.SelectMany(r => r.Hits)];
            }

            Assert.True(DateTime.UtcNow < deadline, "The snapshots were not indexed in time.");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>"path|snapshot,snapshot" per hit, sorted by path; occurrences in the order the reply gives them.</summary>
    private static List<string> Shape(IEnumerable<SearchHit> hits) =>
        [.. hits.Select(h => $"{h.Path}|{string.Join(',', h.Occurrences.Select(o => o.SnapshotId))}").Order(StringComparer.Ordinal)];

    private string CreateSource(string name)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "budget.xlsx"), "alpha");
        File.WriteAllText(Path.Combine(source, "sub", "notes.txt"), "beta");
        return source;
    }

    [GeneratedRegex("Snapshot ([0-9a-f]{64}) saved")]
    private static partial Regex SnapshotSaved();

    /// <summary>Lets indexing run until <see cref="Close"/>, then holds it back until <see cref="Open"/>.</summary>
    private sealed class SwitchableIndexingGate : IndexingGate
    {
        private volatile TaskCompletionSource _open = Opened();

        public void Close() => _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Open() => _open.TrySetResult();

        public override Task WaitAsync(CancellationToken cancellationToken) => _open.Task.WaitAsync(cancellationToken);

        private static TaskCompletionSource Opened()
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.SetResult();
            return source;
        }
    }
}
