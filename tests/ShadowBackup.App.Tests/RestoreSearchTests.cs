using System.ComponentModel;

using Grpc.Core;

using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

/// <summary>
/// Search on the Restore screen over the real service: results arrive while the search still runs, grouped by path
/// with the snapshots holding each, and choosing one opens it in the browser at that snapshot, in its folder.
/// </summary>
public sealed class RestoreSearchTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string RepositoryPath => _temp.Combine("repo");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Results_arrive_while_the_search_runs_grouped_by_path()
    {
        await using var service = await StartServiceAsync();
        var source = _temp.Combine("Reports");
        Directory.CreateDirectory(source);
        // More names than one batch of the service holds, so the results come in several replies.
        for (var i = 0; i < 300; i++)
        {
            File.WriteAllText(Path.Combine(source, $"report {i:D3}.txt"), "qq");
        }

        var first = await BackUpAsync(service, source);
        var second = await BackUpAsync(service, source);
        await using var app = await StartAppAsync(service);
        var search = await app.OnUi(() => app.Restore.Search);
        await app.OnUi(() => search.Query = "REPORT");
        // A snapshot not indexed yet is walked in the repository and its results come at the end, all at once: wait
        // until the service serves the search from its index, name by name.
        var deadline = DateTime.UtcNow.AddSeconds(60);
        do
        {
            Assert.True(DateTime.UtcNow < deadline, "The snapshots were not indexed in time.");
            await Task.Delay(50, Ct);
            await app.OnUi(() => search.SearchCommand.ExecuteAsync(null));
        }
        while (await app.OnUi(() => search.IndexBuilding));

        var seen = new List<(int Count, bool Searching)>();
        await app.OnUi(() => search.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RestoreSearch.ResultCount))
            {
                seen.Add((search.ResultCount, search.IsSearching));
            }
        });

        await app.OnUi(() => search.Query = "REPORT");
        await app.OnUi(() => search.SearchCommand.ExecuteAsync(null));

        // Every file, and the folder "Reports" too.
        Assert.Equal(301, await app.OnUi(() => search.Results.Count));
        Assert.Contains(seen, s => s.Searching && s.Count is > 0 and < 301);
        var result = await app.OnUi(() => search.Results.Single(r => r.Path == @"Reports\report 042.txt"));
        Assert.Equal("report 042.txt", result.Name);
        Assert.Equal("Reports", result.Folder);
        Assert.Equal("laptop", result.RepositoryName);
        Assert.Equal([second, first], result.Snapshots.Select(s => s.Id));
        Assert.Equal("2 bytes", result.Snapshots[0].SizeText);
        Assert.False(await app.OnUi(() => search.IsSearching));
        Assert.Equal("301 results", await app.OnUi(() => search.StatusText));
    }

    [Fact]
    public async Task Choosing_a_result_opens_its_snapshot_in_the_browser_at_its_folder()
    {
        await using var service = await StartServiceAsync();
        var source = _temp.Combine("Documents");
        var deep = Path.Combine(source, "2026", "march");
        Directory.CreateDirectory(deep);
        for (var i = 0; i < 7; i++)
        {
            File.WriteAllText(Path.Combine(deep, $"a{i}.txt"), "filler");
        }

        File.WriteAllText(Path.Combine(deep, "spreadsheet.xlsx"), "march numbers");
        var march = await BackUpAsync(service, source);
        File.WriteAllText(Path.Combine(deep, "spreadsheet.xlsx"), "april numbers");
        var april = await BackUpAsync(service, source);
        await using var app = await StartAppAsync(service);
        // Pages of three entries: the hit is behind "Load more" rows in its folder.
        await app.OnUi(() => app.Restore.Tree.PageSize = 3);
        var search = await app.OnUi(() => app.Restore.Search);
        await app.OnUi(() => search.Query = "spread*");
        await app.OnUi(() => search.SearchCommand.ExecuteAsync(null));
        var hit = await app.OnUi(() => search.Results.Single());

        await app.OnUi(() => search.OpenSnapshotCommand.ExecuteAsync(hit.Snapshots.Single(s => s.Id == march)));

        Assert.Equal(march, (await app.OnUi(() => app.Restore.SelectedSnapshot))?.Id);
        Assert.Equal(march, await app.OnUi(() => app.Restore.Tree.SnapshotId));
        Assert.Equal(@"Documents\2026\march\spreadsheet.xlsx", (await app.OnUi(() => app.Restore.Tree.FocusedRow))?.Path);
        Assert.Equal(@"Documents\2026\march", await app.OnUi(() => app.Restore.Tree.CurrentFolder));
        Assert.Equal(string.Empty, await app.OnUi(() => search.Error));

        // The result itself opens the newest snapshot that holds it.
        await app.OnUi(() => search.OpenCommand.ExecuteAsync(hit));
        Assert.Equal(april, (await app.OnUi(() => app.Restore.SelectedSnapshot))?.Id);
        Assert.Equal(@"Documents\2026\march\spreadsheet.xlsx", (await app.OnUi(() => app.Restore.Tree.FocusedRow))?.Path);
    }

    [Fact]
    public async Task Filters_narrow_the_search_to_a_type_a_folder_and_dates()
    {
        await using var service = await StartServiceAsync();
        var source = _temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "budget"));
        File.WriteAllText(Path.Combine(source, "budget", "budget.xlsx"), "1");
        File.WriteAllText(Path.Combine(source, "budget.txt"), "2");
        await BackUpAsync(service, source);
        await using var app = await StartAppAsync(service);
        var search = await app.OnUi(() => app.Restore.Search);
        await app.OnUi(() => search.Query = "budget");

        async Task<List<string>> PathsAsync()
        {
            await app.OnUi(() => search.SearchCommand.ExecuteAsync(null));
            return await app.OnUi(() => search.Results.Select(r => r.Path).Order(StringComparer.Ordinal).ToList());
        }

        Assert.Equal([@"Documents\budget", @"Documents\budget.txt", @"Documents\budget\budget.xlsx"], await PathsAsync());
        await app.OnUi(() => search.SelectedType = search.TypeChoices.Single(t => t.Type == SnapshotEntryType.Dir));
        Assert.Equal([@"Documents\budget"], await PathsAsync());
        await app.OnUi(() => search.SelectedType = search.TypeChoices[0]);
        await app.OnUi(() => search.Folder = @"Documents\budget");
        Assert.Equal([@"Documents\budget\budget.xlsx"], await PathsAsync());
        await app.OnUi(() => search.Folder = string.Empty);
        await app.OnUi(() => search.SelectedRepository = search.RepositoryChoices.Single(r => r.Name == "laptop"));
        var today = ZonedClock.Istanbul.GetLocalNow();
        await app.OnUi(() => search.To = today.AddDays(-1));
        Assert.Empty(await PathsAsync());
        Assert.Equal("No results", await app.OnUi(() => search.StatusText));
        await app.OnUi(() => search.To = null);
        await app.OnUi(() => search.From = today);
        Assert.Equal(3, (await PathsAsync()).Count);
    }

    private static async Task<TestApp> StartAppAsync(ServiceTestHost service)
    {
        // The index has every snapshot first: else the app reads again once it is complete, under the test's feet.
        await service.UntilIndexedAsync("laptop");
        var app = await TestApp.StartAsync(service);
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        await app.UntilAsync(() => app.Restore.SelectedRepository is not null && !app.Restore.IsLoadingTimeline, "the timeline is loaded");
        return app;
    }

    private async Task<ServiceTestHost> StartServiceAsync()
    {
        var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(RepositoryPath, "laptop", Password);
        return service;
    }

    private static async Task<string> BackUpAsync(ServiceTestHost service, string source)
    {
        using var call = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: Ct);
        RunInfo? ended = null;
        await foreach (var e in call.ResponseStream.ReadAllAsync(Ct))
        {
            if (e.EventCase == RunEvent.EventOneofCase.Ended)
            {
                ended = e.Ended;
            }
        }

        Assert.True(ended is { SnapshotId.Length: > 0 }, $"The backup ended {ended?.Status}: {ended?.Error}");
        return ended!.SnapshotId;
    }
}
