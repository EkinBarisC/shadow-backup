using Grpc.Core;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.App.Tests.Harness;
using ShadowBackup.Contracts;
using ShadowBackup.Service.Index;

namespace ShadowBackup.App.Tests;

/// <summary>
/// While the service has not indexed a repository's snapshots the app says so (the logical size is "at least", the
/// browser, search and history read more slowly), and once the feed tells the index is complete it asks again.
/// </summary>
public sealed class IndexBuildingTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task When_the_index_is_complete_the_usage_the_search_and_the_history_are_read_again_and_the_tree_stays_as_it_is()
    {
        var gate = new ClosedIndexingGate();
        await using var service = await ServiceTestHost.StartAsync(services =>
        {
            ServiceTestHost.ReadLive(services);
            services.RemoveAll<IndexingGate>();
            services.AddSingleton<IndexingGate>(gate);
        });
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await MeasuredAsync(service);
        var source = _temp.Combine("Documents");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        await BackUpAsync(service, source);
        await using var app = await TestApp.StartAsync(service);
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        await app.OnUi(() => app.Repositories.RefreshAsync());
        await app.UntilAsync(() => app.Restore.Tree.SnapshotId is not null && !app.Restore.Tree.IsLoading, "the snapshot is shown");
        var search = await app.OnUi(() => app.Restore.Search);
        await app.OnUi(() => search.Query = "a.txt");
        await app.OnUi(() => search.SearchCommand.ExecuteAsync(null));
        await app.OnUi(() => app.Restore.ShowHistoryAsync(@"Documents\a.txt"));

        await app.UntilAsync(
            () => app.Repositories.Repositories.Count == 1 && app.Repositories.Repositories[0].LogicalText == "Your files in it: at least 0 bytes (still indexing)",
            "the usage says the index is building");
        Assert.True(await app.OnUi(() => app.Restore.Tree.IndexBuilding));
        Assert.True(await app.OnUi(() => search.IndexBuilding));
        Assert.True(await app.OnUi(() => app.Restore.History.IndexBuilding));
        var tree = app.Restore.Tree;
        await app.OnUi(() => tree.ToggleExpandedCommand.ExecuteAsync(tree.Rows.Single(r => r.Path == "Documents")));
        await app.OnUi(() => tree.FocusedRow = tree.Rows.Single(r => r.Path == @"Documents\a.txt"));
        var rowsBefore = await app.OnUi(() => tree.Rows.ToList());

        gate.Open();

        await app.UntilAsync(
            () => app.Repositories.Repositories[0].LogicalText == "Your files in it: 5 bytes"
                && !app.Restore.Tree.IndexBuilding && !app.Restore.Tree.IsLoading
                && !search.IndexBuilding && !search.IsSearching
                && !app.Restore.History.IndexBuilding && !app.Restore.History.IsLoading,
            "the app asks again once the index is complete");
        Assert.Equal([@"Documents\a.txt"], await app.OnUi(() => search.Results.Select(r => r.Path).ToList()));
        Assert.Single(await app.OnUi(() => app.Restore.History.Versions.ToList()));

        // The tree is not read again: the user stays where they were, with nothing taken away under them.
        Assert.Equal(rowsBefore, await app.OnUi(() => tree.Rows.ToList()));
        Assert.Equal(@"Documents\a.txt", await app.OnUi(() => tree.FocusedRow?.Path));
    }

    /// <summary>Waits for the empty repository's first measurement, so the backup's index request starts a new one.</summary>
    private static async Task MeasuredAsync(ServiceTestHost service)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (await service.RepositoriesClient().GetUsageAsync(new GetRepositoryUsageRequest { Repository = "laptop" }, cancellationToken: Ct)
            is not { MeasuredAt: not null, IndexBuilding: false })
        {
            Assert.True(DateTime.UtcNow < deadline, "The repository was not measured in time.");
            await Task.Delay(50, Ct);
        }
    }

    private static async Task BackUpAsync(ServiceTestHost service, string source)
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
    }
}
