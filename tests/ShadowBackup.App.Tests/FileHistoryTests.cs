using Grpc.Core;

using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

/// <summary>
/// File history on the Restore screen over the real service: a file's distinct versions, restoring a chosen one, and
/// opening a past version (a one-file restore into the user's temp folder, then "open with the default app").
/// </summary>
public sealed class FileHistoryTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string RepositoryPath => _temp.Combine("repo");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_history_of_a_file_in_the_tree_lists_its_versions_and_a_chosen_one_is_restored()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        var file = Path.Combine(source, "report.txt");
        File.WriteAllText(file, "first draft");
        var first = await BackUpAsync(service, source);
        File.WriteAllText(file, "second draft, longer");
        var second = await BackUpAsync(service, source);
        var third = await BackUpAsync(service, source);
        File.WriteAllText(file, "third");
        await using var app = await StartAppAsync(service);
        var restore = app.Restore;
        await app.OnUi(() => restore.Tree.ToggleExpandedCommand.ExecuteAsync(restore.Tree.Rows[0]));

        var row = await app.OnUi(() => restore.Tree.Rows.Single(r => r.Name == "report.txt"));
        await app.OnUi(() => restore.ShowHistoryCommand.ExecuteAsync(row));

        var history = restore.History;
        Assert.Equal(@"Documents\report.txt", await app.OnUi(() => history.Path));
        var versions = await app.OnUi(() => history.Versions.ToList());
        Assert.Equal(
            [
                ("11 bytes", new[] { first }),
                ("20 bytes", new[] { second, third }),
            ],
            versions.Select(v => (v.SizeText, v.Snapshots.Select(s => s.Id).ToArray())));
        Assert.Equal(["11 bytes · In 1 snapshot", "20 bytes · In 2 snapshots"], versions.Select(v => v.DetailsText));
        Assert.Equal(string.Empty, await app.OnUi(() => history.Error));

        var target = _temp.Combine("restored");
        await app.OnUi(() =>
        {
            restore.RestoreToOriginalLocation = false;
            restore.TargetFolder = target;
        });
        await app.OnUi(() => restore.RestoreVersionCommand.ExecuteAsync(versions[0]));

        Assert.Equal(string.Empty, await app.OnUi(() => restore.Error));
        Assert.Equal("first draft", File.ReadAllText(Path.Combine(target, "Documents", "report.txt")));
        Assert.Equal($"Restored 1 file (11 bytes) to {target}.", await app.OnUi(() => restore.Summary));

        // To the original location, keeping both: the current file stays and the version is put beside it.
        await app.OnUi(() => restore.RestoreToOriginalLocation = true);
        await app.OnUi(() => restore.RestoreVersionCommand.ExecuteAsync(versions[1]));

        Assert.Equal(string.Empty, await app.OnUi(() => restore.Error));
        Assert.Equal("third", File.ReadAllText(file));
        Assert.Equal("second draft, longer", File.ReadAllText(Path.Combine(source, "report (1).txt")));
    }

    [Fact]
    public async Task Opening_a_past_version_restores_it_into_the_temp_folder_and_opens_it_with_the_default_app()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        var file = Path.Combine(source, "report.txt");
        File.WriteAllText(file, "first draft");
        await BackUpAsync(service, source);
        File.WriteAllText(file, "second draft");
        await BackUpAsync(service, source);
        File.WriteAllText(file, "current");
        await using var app = await StartAppAsync(service);
        var restore = app.Restore;

        await app.OnUi(() => restore.ShowHistoryAsync(@"Documents\report.txt"));
        var oldest = await app.OnUi(() => restore.History.Versions[0]);
        await app.OnUi(() => restore.OpenVersionCommand.ExecuteAsync(oldest));

        var opened = Assert.Single(app.Launcher.Opened);
        try
        {
            Assert.Equal(string.Empty, await app.OnUi(() => restore.Error));
            Assert.StartsWith(Path.GetTempPath(), opened, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("report.txt", Path.GetFileName(opened));
            Assert.Equal("first draft", File.ReadAllText(opened));
            Assert.Equal("current", File.ReadAllText(file));

            // Opening it again opens the same copy, not a second one beside it.
            await app.OnUi(() => restore.OpenVersionCommand.ExecuteAsync(oldest));
            Assert.Equal([opened, opened], app.Launcher.Opened);
        }
        finally
        {
            File.Delete(opened);
        }
    }

    [Fact]
    public async Task A_folder_has_no_history()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        File.WriteAllText(Path.Combine(source, "report.txt"), "first draft");
        await BackUpAsync(service, source);
        await using var app = await StartAppAsync(service);
        var restore = app.Restore;

        var folder = await app.OnUi(() => restore.Tree.Rows[0]);
        var file = await app.OnUi(async () =>
        {
            await restore.Tree.ToggleExpandedCommand.ExecuteAsync(folder);
            return restore.Tree.Rows.Single(r => r.Name == "report.txt");
        });

        Assert.False(await app.OnUi(() => restore.ShowHistoryCommand.CanExecute(folder)));
        Assert.True(await app.OnUi(() => restore.ShowHistoryCommand.CanExecute(file)));
    }

    private static async Task<TestApp> StartAppAsync(ServiceTestHost service)
    {
        // The index has every snapshot first: else the app reads again once it is complete, under the test's feet.
        await service.UntilIndexedAsync("laptop");
        var app = await TestApp.StartAsync(service);
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        await app.UntilAsync(
            () => app.Restore.SelectedRepository is not null && !app.Restore.IsLoadingTimeline && app.Restore.Tree.Rows.Count > 0 && !app.Restore.Tree.IsLoading,
            "the newest snapshot is shown");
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

    private string CreateSource(string name)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(source);
        return source;
    }
}
