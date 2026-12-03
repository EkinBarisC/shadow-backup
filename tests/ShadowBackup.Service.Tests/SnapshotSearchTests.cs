using System.Text.RegularExpressions;

using Grpc.Core;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Index;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// <c>Snapshots.Search</c>: names matching a substring or a wildcard pattern across the snapshots a caller may see,
/// grouped by path with the snapshots holding each, from the index cache or (for a snapshot not indexed yet) the
/// repository.
/// </summary>
public sealed partial class SnapshotSearchTests : IDisposable
{
    private const string Password = "correct horse battery staple";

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
}
