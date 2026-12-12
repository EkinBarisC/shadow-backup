using System.Runtime.InteropServices;

using ShadowBackup.App.Tests.Harness;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

/// <summary>
/// "Update now" in Settings, over the real service and a local fake of GitHub Releases, with a fake at the shell edge
/// that records the elevated msiexec instead of starting it: the warning about runs in progress, the download's progress
/// and cancel, the installer started with the service's verified MSI and a log beside it, a cancelled UAC prompt, and a
/// download that fails its checksum.
/// </summary>
public sealed class UpdateNowTests : IDisposable
{
    private const string Password = "update-now-test-password";

    /// <summary>Large enough that the service tells progress before the end (it tells every 256 KiB).</summary>
    private const int MsiSize = 1024 * 1024;

    private static readonly string Architecture = RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";

    private static readonly string Msi = FakeRelease.MsiName(ProductVersion.Next, Architecture);

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Update_now_downloads_with_progress_then_starts_the_installer_with_the_verified_MSI_and_a_log_beside_it()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release());
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        await OfferedAsync(app);
        feed.HoldDownloadsAfter(MsiSize * 3 / 4);

        var updating = Task.CompletedTask;
        await app.OnUi(() => { updating = app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null); });
        await app.UntilAsync(() => app.Settings.Updates.DownloadPercent > 0, "the download shows its progress");
        var downloading = await app.OnUi(() => (app.Settings.Updates.IsDownloading, app.Settings.Updates.DownloadPercent, app.Settings.Updates.DownloadProgressText, app.Settings.Updates.UpdateNowCommand.CanExecute(null)));
        feed.ReleaseDownloads();
        await updating;

        Assert.True(downloading.IsDownloading);
        Assert.InRange(downloading.DownloadPercent, 1, 99);
        Assert.Matches(@"^\d+(\.\d)? KB of 1(\.0)? MB$", downloading.DownloadProgressText);
        Assert.False(downloading.Item4, "Update now runs once at a time.");
        var verified = (await new Updates.UpdatesClient(service.CreateChannel()).GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct)).DownloadedPath;
        var (msi, log) = Assert.Single(app.InstallerLauncher.Asked);
        Assert.Equal(Path.Join(service.DataDirectory, "Updates", Msi), verified);
        Assert.Equal(verified, msi);
        Assert.Equal(Path.GetDirectoryName(verified), Path.GetDirectoryName(log));
        Assert.Matches($@"^install-{System.Text.RegularExpressions.Regex.Escape(ProductVersion.Next)}-\d{{8}}-\d{{6}}\.log$", Path.GetFileName(log));
        Assert.Empty(app.Confirmations.Asked);
        Assert.False(await app.OnUi(() => app.Settings.Updates.IsDownloading));
        Assert.Empty(await app.OnUi(() => app.Settings.Updates.UpdateNowError));
        Assert.Equal(
            $"Installing version {ProductVersion.Next}. Shadow Backup closes and starts again when the update is done.",
            await app.OnUi(() => app.Settings.Updates.UpdateNowStatus));
    }

    [Fact]
    public async Task Update_now_warns_that_runs_in_progress_will_be_interrupted_and_does_nothing_when_the_user_waits()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release());
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate), feed.Setting);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = Directory.CreateDirectory(_temp.Combine("Documents")).FullName;
        await File.WriteAllTextAsync(Path.Join(source, "held.txt"), "held", Ct);
        await using var app = await TestApp.StartAsync(service);
        await OfferedAsync(app);
        var backup = service.Cli().RunAsync("backup", source, "--repo", "laptop");
        await gate.Reached;
        await app.UntilAsync(() => app.Session.Live.ActiveRuns.Count == 1, "the app sees the run");
        app.Confirmations.Answer = false;

        await app.OnUi(() => app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null));
        gate.Release();
        await backup;

        var (title, text) = Assert.Single(app.Confirmations.Asked);
        Assert.Equal("Updating now stops the runs in progress", title);
        Assert.Equal(
            "1 run is in progress. Updating stops the service, so it ends as Interrupted; the next backup reuses what it already stored. You can wait until it ends and update then.",
            text);
        Assert.Equal(0, feed.MsiRequests);
        Assert.Empty(app.InstallerLauncher.Asked);
        Assert.Empty(await app.OnUi(() => app.Settings.Updates.UpdateNowStatus));
    }

    [Fact]
    public async Task Cancel_stops_the_download_and_leaves_the_update_on_offer()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release());
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        await OfferedAsync(app);
        feed.HoldDownloadsAfter(MsiSize / 2);

        var updating = Task.CompletedTask;
        await app.OnUi(() => { updating = app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null); });
        await app.UntilAsync(() => app.Settings.Updates.DownloadPercent > 0, "the download shows its progress");
        await app.OnUi(() => app.Settings.Updates.CancelUpdateCommand.Execute(null));
        await updating;

        Assert.False(await app.OnUi(() => app.Settings.Updates.IsDownloading));
        Assert.Empty(await app.OnUi(() => app.Settings.Updates.UpdateNowError));
        Assert.Empty(await app.OnUi(() => app.Settings.Updates.UpdateNowStatus));
        Assert.True(await app.OnUi(() => app.Settings.Updates.HasAvailableUpdate));
        Assert.True(await app.OnUi(() => app.Settings.Updates.UpdateNowCommand.CanExecute(null)));
        Assert.Empty(app.InstallerLauncher.Asked);
    }

    [Fact]
    public async Task A_cancelled_UAC_prompt_changes_nothing()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release());
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        await OfferedAsync(app);
        app.InstallerLauncher.DeclineUac = true;

        await app.OnUi(() => app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null));

        Assert.Single(app.InstallerLauncher.Asked);
        Assert.Empty(await app.OnUi(() => app.Settings.Updates.UpdateNowStatus));
        Assert.Empty(await app.OnUi(() => app.Settings.Updates.UpdateNowError));
        Assert.False(await app.OnUi(() => app.Settings.Updates.IsDownloading));
        Assert.True(await app.OnUi(() => app.Settings.Updates.HasAvailableUpdate));
        Assert.True(await app.OnUi(() => app.Settings.Updates.UpdateNowCommand.CanExecute(null)));
    }

    [Fact]
    public async Task A_download_that_fails_its_checksum_is_shown_and_nothing_is_started()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release() with { Corrupted = new HashSet<string> { Msi } });
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        await OfferedAsync(app);

        await app.OnUi(() => app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null));

        Assert.Equal(
            $"The downloaded {Msi} does not match the checksum its release publishes, so it was deleted. Nothing was installed.",
            await app.OnUi(() => app.Settings.Updates.UpdateNowError));
        Assert.Empty(app.InstallerLauncher.Asked);
        Assert.False(await app.OnUi(() => app.Settings.Updates.IsDownloading));
        Assert.Empty(await app.OnUi(() => app.Settings.Updates.UpdateNowStatus));
    }

    /// <summary>Version <see cref="ProductVersion.Next"/> with an MSI of <see cref="MsiSize"/> bytes for this architecture.</summary>
    private static FakeRelease Release() => new FakeRelease($"v{ProductVersion.Next}").Add(Msi, MsiSize).ListingAll();

    /// <summary>"Check now" found the update, and Settings offers it.</summary>
    private static async Task OfferedAsync(TestApp app)
    {
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        await app.OnUi(() => app.Settings.Updates.CheckNowCommand.ExecuteAsync(null));
        await app.UntilAsync(() => app.Settings.Updates.HasAvailableUpdate && app.Settings.Updates.UpdateNowCommand.CanExecute(null), "Settings offers the update");
    }
}
