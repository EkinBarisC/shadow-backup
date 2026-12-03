using Grpc.Core;

using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;
using ShadowBackup.Format;
using ShadowBackup.Snapshots;
using ShadowBackup.Storage;

namespace ShadowBackup.App.Tests;

/// <summary>
/// The Restore screen over the real service: the timeline of snapshots grouped by local day, the flattened tree that
/// loads folders through paged Browse, and multi-select restore with each conflict policy, checked by the bytes on disk.
/// </summary>
public sealed class RestoreTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string RepositoryPath => _temp.Combine("repo");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_timeline_groups_snapshots_by_local_day_newest_first_and_filters_by_plan()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        await service.PlansClient().CreateAsync(
            new CreatePlanRequest { Definition = new PlanDefinition { Name = "Docs", Repository = "laptop", Sources = { source } } }, cancellationToken: Ct);
        var planned = await RedateAsync(
            await RunPlanAsync(service, "Docs"),
            new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 11, 1, 20, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 11, 1, 22, 30, 0, TimeSpan.Zero));
        var manual = await RedateAsync(await BackUpAsync(service, source), new DateTimeOffset(2026, 11, 3, 10, 0, 0, TimeSpan.Zero));

        await using var app = await StartAppAsync(service);

        // In Istanbul (UTC+3) 22:30 UTC on November 1 is already November 2.
        Assert.Equal(
            [
                "2026-11-03: " + manual[0][..8] + " 13:00",
                "2026-11-02: " + planned[2][..8] + " 01:30",
                "2026-11-01: " + planned[1][..8] + " 23:00, " + planned[0][..8] + " 12:00",
            ],
            await app.OnUi(() => Timeline(app.Restore)));
        // The size is what the backup added: the manual backup found nothing new after the plan's.
        var newest = await app.OnUi(() => app.Restore.Timeline[0].Snapshots[0]);
        var oldest = await app.OnUi(() => app.Restore.Timeline[^1].Snapshots[^1]);
        Assert.Equal("Succeeded", newest.OutcomeText);
        Assert.Equal("0 bytes new", newest.SizeText);
        Assert.Equal("Docs", oldest.PlanName);
        Assert.True(oldest.Size > 0);
        Assert.Matches(@"^\d+(\.\d)? KB new$", oldest.SizeText);
        Assert.Equal(manual[0], (await app.OnUi(() => app.Restore.SelectedSnapshot))?.Id);

        await app.OnUi(() => app.Restore.SelectedPlan = app.Restore.Plans.Single(p => p.Name == "Docs"));
        await app.UntilAsync(() => app.Restore.Timeline.Count == 2, "the timeline shows only the plan's snapshots");
        Assert.Equal(
            [
                "2026-11-02: " + planned[2][..8] + " 01:30",
                "2026-11-01: " + planned[1][..8] + " 23:00, " + planned[0][..8] + " 12:00",
            ],
            await app.OnUi(() => Timeline(app.Restore)));
    }

    private static List<string> Timeline(RestoreViewModel restore) =>
        [.. restore.Timeline.Select(day => $"{day.Date:yyyy-MM-dd}: " + string.Join(", ", day.Snapshots.Select(s => $"{s.Id[..8]} {s.Time:HH:mm}")))];

    private static async Task<TestApp> StartAppAsync(ServiceTestHost service)
    {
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
        return await EndedSnapshotAsync(call.ResponseStream);
    }

    private static async Task<string> RunPlanAsync(ServiceTestHost service, string plan)
    {
        using var call = service.PlansClient().Run(new RunPlanRequest { Plan = plan }, cancellationToken: Ct);
        return await EndedSnapshotAsync(call.ResponseStream);
    }

    private static async Task<string> EndedSnapshotAsync(IAsyncStreamReader<RunEvent> events)
    {
        RunInfo? ended = null;
        await foreach (var e in events.ReadAllAsync(Ct))
        {
            if (e.EventCase == RunEvent.EventOneofCase.Ended)
            {
                ended = e.Ended;
            }
        }

        Assert.True(ended is { SnapshotId.Length: > 0 }, $"The backup ended {ended?.Status}: {ended?.Error}");
        return ended!.SnapshotId;
    }

    /// <summary>Replaces snapshot <paramref name="id"/> with copies taken at <paramref name="times"/>; their IDs, in that order.</summary>
    private async Task<string[]> RedateAsync(string id, params DateTimeOffset[] times)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(RepositoryPath), Credential.FromPassword(Password), Ct);
        var store = new SnapshotStore(repository.Backend, repository.Keys);
        var template = await store.ReadAsync(id, Ct);
        var ids = new string[times.Length];
        for (var i = 0; i < times.Length; i++)
        {
            ids[i] = await store.WriteAsync(template with { Time = times[i] }, Ct);
        }

        await repository.Backend.DeleteAsync(RepositoryLayout.SnapshotName(id), Ct);
        return ids;
    }

    private string CreateSource(string name)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "beta");
        return source;
    }
}
