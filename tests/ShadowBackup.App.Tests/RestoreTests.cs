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
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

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

    [Fact]
    public async Task A_standard_user_sees_only_their_own_snapshots_and_an_administrator_sees_every_one()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        var mine = await BackUpAsync(service, source);
        var theirs = await PlantSnapshotAsync(source, OtherSid);
        var unowned = await PlantSnapshotAsync(source, ownerSid: null);

        await using var app = await StartAppAsync(service);

        var shown = await app.OnUi(() => app.Restore.Timeline.SelectMany(d => d.Snapshots).Select(s => s.Id).Order(StringComparer.Ordinal).ToList());
        Assert.Equal(
            Elevation.IsElevated ? new[] { mine, theirs, unowned }.Order(StringComparer.Ordinal) : [mine],
            shown);
    }

    [Fact]
    public async Task Expanding_a_large_folder_inserts_its_children_a_page_at_a_time_below_it()
    {
        await using var service = await StartServiceAsync();
        var big = _temp.Combine("Big");
        Directory.CreateDirectory(Path.Combine(big, "sub"));
        for (var i = 0; i < 1234; i++)
        {
            File.WriteAllText(Path.Combine(big, $"f{i:0000}.txt"), new string('x', i % 7));
        }

        await BackUpAsync(service, big);
        var expected = Directory.EnumerateFileSystemEntries(big).Select(e => Path.GetFileName(e)!).Order(StringComparer.Ordinal).ToList();
        await using var app = await StartAppAsync(service);
        var tree = app.Restore.Tree;
        await app.OnUi(() => tree.PageSize = 500);
        await app.UntilAsync(() => tree.Rows.Count == 1 && !tree.IsLoading, "the snapshot's top level is shown");

        var root = await app.OnUi(() => tree.Rows[0]);
        Assert.Equal(("Big", true, 0), (root.Name, root.IsFolder, root.Depth));
        await await app.OnUi(() => tree.ToggleExpandedCommand.ExecuteAsync(root));

        // The first page sits below the folder, one level deeper, followed by a row that loads the next page.
        var rows = await app.OnUi(() => tree.Rows.ToList());
        Assert.Equal(1 + 500 + 1, rows.Count);
        Assert.True(root.IsExpanded);
        Assert.Equal(expected.Take(500), rows.Skip(1).Take(500).Select(r => r.Name));
        Assert.All(rows.Skip(1), r => Assert.Equal(1, r.Depth));
        Assert.True(rows[^1].IsMore);
        var f0006 = rows.Single(r => r.Name == "f0006.txt");
        Assert.Equal((6L, "6 bytes", @"Big\f0006.txt", false), (f0006.Size, f0006.SizeText, f0006.Path, f0006.IsFolder));
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(big, "f0006.txt")), f0006.Modified!.Value.UtcDateTime);
        Assert.True(f0006.IsChanged);

        while (await app.OnUi(() => tree.Rows[^1].IsMore))
        {
            await await app.OnUi(() => tree.LoadMoreCommand.ExecuteAsync(tree.Rows[^1]));
        }

        Assert.Equal(expected, await app.OnUi(() => tree.Rows.Skip(1).Select(r => r.Name).ToList()));

        // Collapsing takes the children out again.
        await await app.OnUi(() => tree.ToggleExpandedCommand.ExecuteAsync(root));
        Assert.Equal([root], await app.OnUi(() => tree.Rows.ToList()));
        Assert.False(root.IsExpanded);
    }

    [Fact]
    public async Task Switching_snapshots_keeps_the_open_folders_and_the_focused_entry()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        await BackUpAsync(service, source);
        File.WriteAllText(Path.Combine(source, "sub", "c.txt"), "gamma");
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "beta, edited");
        await BackUpAsync(service, source);
        await using var app = await StartAppAsync(service);
        var tree = app.Restore.Tree;
        await app.UntilAsync(() => tree.Rows.Count == 1 && !tree.IsLoading, "the newest snapshot is shown");

        await await app.OnUi(() => tree.ToggleExpandedCommand.ExecuteAsync(tree.Rows[0]));
        await await app.OnUi(() => tree.ToggleExpandedCommand.ExecuteAsync(tree.Rows.Single(r => r.Name == "sub")));
        await app.OnUi(() => tree.FocusedRow = tree.Rows.Single(r => r.Name == "c.txt"));
        Assert.Equal(
            [@"Documents", @"Documents\a.txt", @"Documents\sub", @"Documents\sub\b.txt *", @"Documents\sub\c.txt *"],
            await app.OnUi(() => Shape(tree)));

        // The older snapshot has no c.txt: the same folders open and the focus goes to its folder.
        await app.OnUi(() => app.Restore.SelectedSnapshot = app.Restore.Timeline.SelectMany(d => d.Snapshots).Last());
        await app.UntilAsync(() => !tree.IsLoading && tree.Rows.Count == 4, "the older snapshot is shown");
        Assert.Equal(
            [@"Documents", @"Documents\a.txt *", @"Documents\sub", @"Documents\sub\b.txt *"],
            await app.OnUi(() => Shape(tree)));
        Assert.Equal(@"Documents\sub", (await app.OnUi(() => tree.FocusedRow))?.Path);
        Assert.Equal(@"Documents", await app.OnUi(() => tree.CurrentFolder));

        await app.OnUi(() => tree.FocusedRow = tree.Rows.Single(r => r.Name == "b.txt"));
        await app.OnUi(() => app.Restore.SelectedSnapshot = app.Restore.Timeline.SelectMany(d => d.Snapshots).First());
        await app.UntilAsync(() => !tree.IsLoading && tree.Rows.Count == 5, "the newer snapshot is shown again");
        Assert.Equal(@"Documents\sub\b.txt", (await app.OnUi(() => tree.FocusedRow))?.Path);
        Assert.Equal(@"Documents\sub", await app.OnUi(() => tree.CurrentFolder));
    }

    [Fact]
    public async Task The_tree_answers_the_keyboard_like_a_tree()
    {
        await using var service = await StartServiceAsync();
        await BackUpAsync(service, CreateSource("Documents"));
        await using var app = await StartAppAsync(service);
        var tree = app.Restore.Tree;
        await app.UntilAsync(() => tree.Rows.Count == 1 && !tree.IsLoading, "the snapshot is shown");
        Assert.Equal("Documents", (await app.OnUi(() => tree.FocusedRow))?.Path);

        // Right opens a closed folder, then moves into it; Down and Up move; End and Home jump.
        await await app.OnUi(() => tree.ExpandCommand.ExecuteAsync(null));
        Assert.Equal(3, await app.OnUi(() => tree.Rows.Count));
        Assert.Equal("Documents", (await app.OnUi(() => tree.FocusedRow))?.Path);
        await await app.OnUi(() => tree.ExpandCommand.ExecuteAsync(null));
        Assert.Equal(@"Documents\a.txt", (await app.OnUi(() => tree.FocusedRow))?.Path);
        await app.OnUi(() => tree.MoveDownCommand.Execute(null));
        Assert.Equal(@"Documents\sub", (await app.OnUi(() => tree.FocusedRow))?.Path);
        await await app.OnUi(() => tree.ExpandCommand.ExecuteAsync(null));
        await app.OnUi(() => tree.MoveToLastCommand.Execute(null));
        Assert.Equal(@"Documents\sub\b.txt", (await app.OnUi(() => tree.FocusedRow))?.Path);
        await app.OnUi(() => tree.MoveDownCommand.Execute(null));
        Assert.Equal(@"Documents\sub\b.txt", (await app.OnUi(() => tree.FocusedRow))?.Path);

        // Space checks; Left moves to the folder, then closes it.
        await app.OnUi(() => tree.ToggleCheckedCommand.Execute(null));
        Assert.Equal([@"Documents\sub\b.txt"], await app.OnUi(() => tree.CheckedPaths));
        await app.OnUi(() => tree.CollapseCommand.Execute(null));
        Assert.Equal(@"Documents\sub", (await app.OnUi(() => tree.FocusedRow))?.Path);
        await app.OnUi(() => tree.CollapseCommand.Execute(null));
        Assert.Equal([@"Documents", @"Documents\a.txt", @"Documents\sub"], await app.OnUi(() => tree.Rows.Select(r => r.Path).ToList()));

        // A checked folder stands for all of it.
        await app.OnUi(() => tree.ToggleCheckedCommand.Execute(null));
        await app.OnUi(() => tree.MoveToFirstCommand.Execute(null));
        Assert.Equal("Documents", (await app.OnUi(() => tree.FocusedRow))?.Path);
        await app.OnUi(() => tree.MoveUpCommand.Execute(null));
        Assert.Equal("Documents", (await app.OnUi(() => tree.FocusedRow))?.Path);
        Assert.Equal([@"Documents\sub"], await app.OnUi(() => tree.CheckedPaths));
        await app.OnUi(() => tree.ToggleCheckedCommand.Execute(null));
        Assert.Equal(["Documents"], await app.OnUi(() => tree.CheckedPaths));
        Assert.Equal(3, await app.OnUi(() => tree.CheckedCount));
        await app.OnUi(() => tree.CollapseCommand.Execute(null));
        Assert.Equal(["Documents"], await app.OnUi(() => tree.Rows.Select(r => r.Path).ToList()));
    }

    private static List<string> Shape(SnapshotTree tree) => [.. tree.Rows.Select(r => r.Path + (r.IsChanged ? " *" : string.Empty))];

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

    /// <summary>A snapshot of <paramref name="source"/> owned by <paramref name="ownerSid"/> (or unowned), written directly into the repository.</summary>
    private async Task<string> PlantSnapshotAsync(string source, string? ownerSid)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(RepositoryPath), Credential.FromPassword(Password), Ct);
        repository.FileSystem = Windows.WindowsFileSystemMetadata.Instance;
        var result = await repository.BackupAsync(new BackupRequest([source]) { OwnerSid = ownerSid, ForceReread = true }, Ct);
        return result.SnapshotId ?? throw new InvalidOperationException($"The planted backup ended {result.Outcome}: {result.Error}");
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
