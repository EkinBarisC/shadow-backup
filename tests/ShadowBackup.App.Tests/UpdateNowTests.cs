using System.Runtime.InteropServices;

using ShadowBackup.App.Shell;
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
        Assert.Empty(app.Confirmations.Requests);
        Assert.False(await app.OnUi(() => app.Settings.Updates.IsDownloading));
        Assert.Empty(await app.OnUi(() => app.Settings.Updates.UpdateNowError));
        Assert.Equal(
            $"Installing version {ProductVersion.Next}. Shadow Backup closes and starts again when the update is done.",
            await app.OnUi(() => app.Settings.Updates.UpdateNowStatus));
    }

    [Fact]
    public async Task Update_now_during_a_backup_names_it_and_offers_to_update_when_it_finishes_and_Cancel_does_nothing()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release());
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate), feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        var backup = await StartHeldPlanBackupAsync(service, app, gate);
        await CountedAsync(app);
        await OfferedAsync(app);
        app.Confirmations.Choice = ConfirmationChoice.Cancel;

        await app.OnUi(() => app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null));
        gate.Release();
        await backup;
        await app.UntilAsync(() => app.Session.Live.ActiveRuns.Count == 0, "the runs ended");

        // "Docs" (4 bytes) read of the 8 bytes the sources hold; held still, so no rate yet and no time left.
        var dialog = Assert.Single(app.Confirmations.Requests);
        Assert.Equal("The Docs backup is running", dialog.Title);
        Assert.Equal(
            "The backup is at 50%. Updating now stops the service, so the run ends as Interrupted; the next backup reuses what it already stored.",
            dialog.Text);
        Assert.Equal(("Update when it finishes", "Update now", "Cancel"), (dialog.Confirm, dialog.Alternative, dialog.Cancel));
        Assert.Equal(ConfirmationChoice.Confirm, dialog.Default);
        Assert.Equal(50, dialog.Progress);
        Assert.Equal(0, feed.MsiRequests);
        Assert.Empty(app.InstallerLauncher.Asked);
        Assert.Empty(await app.OnUi(() => app.Settings.Updates.UpdateNowStatus));
        Assert.False(await app.OnUi(() => app.Settings.Updates.IsUpdatePending));
    }

    [Fact]
    public async Task Before_a_backup_has_counted_its_sources_the_dialog_gives_no_percent_or_time_left()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release());
        var gate = GatedFileSystem.HoldingClassifyOf("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate), feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        var backup = await StartHeldPlanBackupAsync(service, app, gate);
        await OfferedAsync(app);
        app.Confirmations.Choice = ConfirmationChoice.Cancel;

        await app.OnUi(() => app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null));
        gate.Release();
        await backup;

        var dialog = Assert.Single(app.Confirmations.Requests);
        Assert.Equal(
            "Updating now stops the service, so the run ends as Interrupted; the next backup reuses what it already stored.",
            dialog.Text);
        Assert.Null(dialog.Progress);
    }

    [Fact]
    public async Task For_a_backup_whose_count_failed_the_dialog_gives_no_percent_or_time_left()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release());
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(new CountBreakingFileSystem(gate)), feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        var backup = await StartHeldPlanBackupAsync(service, app, gate);
        await app.UntilAsync(
            () => app.Session.Live.ActiveRuns.Values.Single().Progress?.Backup is { CountingFailed: true, Files: 1 },
            "the live state knows the count failed");
        await OfferedAsync(app);
        app.Confirmations.Choice = ConfirmationChoice.Cancel;

        await app.OnUi(() => app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null));
        gate.Release();
        await backup;

        var dialog = Assert.Single(app.Confirmations.Requests);
        Assert.Equal(
            "Updating now stops the service, so the run ends as Interrupted; the next backup reuses what it already stored.",
            dialog.Text);
        Assert.Null(dialog.Progress);
    }

    [Fact]
    public async Task The_dialog_says_the_backup_percent_and_about_how_long_is_left_as_Home_does()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release());
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate), feed.Setting);
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        await using var app = await TestApp.StartAsync(service, liveClock: clock);
        var backup = await StartHeldPlanBackupAsync(service, app, gate);
        var runId = await CountedAsync(app);
        await OfferedAsync(app);
        await app.UntilAsync(() => app.Home.Runs.Count == 1, "Home shows the run");
        app.Confirmations.Choice = ConfirmationChoice.Cancel;

        // A minute on, 600 more bytes are done of 6,604: 10 bytes a second, so 6,000 bytes take 10 minutes.
        clock.Advance(TimeSpan.FromMinutes(1));
        var home = await app.OnUi(() =>
        {
            app.Session.Live.Apply(HomeTests.BackupProgressOf(runId, done: 604, total: 6604));
            _ = app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null);
            return (app.Home.Runs[0].PercentText, app.Home.Runs[0].TimeLeftText);
        });
        gate.Release();
        await backup;

        var dialog = Assert.Single(app.Confirmations.Requests);
        Assert.Equal(("9%", "about 10 minutes left"), home);
        Assert.Equal(
            "The backup is at 9%, about 10 minutes left. Updating now stops the service, so the run ends as Interrupted; the next backup reuses what it already stored.",
            dialog.Text);
        Assert.Equal(9, dialog.Progress);
    }

    [Fact]
    public async Task The_dialog_says_the_backup_percent_and_time_left_in_Turkish_with_the_percent_sign_first()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release());
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate), feed.Setting);
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish, liveClock: clock);
        var backup = await StartHeldPlanBackupAsync(service, app, gate);
        var runId = await CountedAsync(app);
        await OfferedAsync(app);
        app.Confirmations.Choice = ConfirmationChoice.Cancel;

        clock.Advance(TimeSpan.FromMinutes(1));
        await app.OnUi(() =>
        {
            app.Session.Live.Apply(HomeTests.BackupProgressOf(runId, done: 604, total: 6604));
            return app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null);
        });
        gate.Release();
        await backup;

        var dialog = Assert.Single(app.Confirmations.Requests);
        Assert.StartsWith("Yedekleme %9 noktasında, yaklaşık 10 dakika kaldı. ", dialog.Text, StringComparison.Ordinal);
        Assert.Equal(9, dialog.Progress);
    }

    [Fact]
    public async Task Update_when_it_finishes_starts_the_update_only_after_the_run_ends()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release());
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate), feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        var backup = await StartHeldPlanBackupAsync(service, app, gate);
        await OfferedAsync(app);
        app.Confirmations.Choice = ConfirmationChoice.Confirm;

        await app.OnUi(() => app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null));
        var waiting = await app.OnUi(() => (app.Settings.Updates.IsUpdatePending, app.Settings.Updates.UpdateNowStatus, app.Settings.Updates.CancelUpdateCommand.CanExecute(null)));
        var askedWhileRunning = app.InstallerLauncher.Asked.Count;
        var requestedWhileRunning = feed.MsiRequests;
        gate.Release();
        await backup;
        await app.UntilAsync(() => app.InstallerLauncher.Asked.Count == 1, "the update starts once no run is in progress");

        Assert.True(waiting.IsUpdatePending);
        Assert.Equal("The update starts when the run in progress finishes.", waiting.UpdateNowStatus);
        Assert.True(waiting.Item3, "A pending update can be cancelled.");
        Assert.Equal(0, askedWhileRunning);
        Assert.Equal(0, requestedWhileRunning);
        Assert.Single(app.Confirmations.Requests);
        Assert.False(await app.OnUi(() => app.Settings.Updates.IsUpdatePending));
    }

    [Fact]
    public async Task Cancel_clears_a_pending_update_so_nothing_starts_when_the_run_ends()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release());
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate), feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        var backup = await StartHeldPlanBackupAsync(service, app, gate);
        await OfferedAsync(app);
        app.Confirmations.Choice = ConfirmationChoice.Confirm;

        await app.OnUi(() => app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null));
        await app.OnUi(() => app.Settings.Updates.CancelUpdateCommand.Execute(null));
        gate.Release();
        await backup;
        await app.UntilAsync(() => app.Session.Live.ActiveRuns.Count == 0, "the runs ended");

        Assert.False(await app.OnUi(() => app.Settings.Updates.IsUpdatePending));
        Assert.False(await app.OnUi(() => app.Settings.Updates.IsDownloading));
        Assert.Empty(await app.OnUi(() => app.Settings.Updates.UpdateNowStatus));
        Assert.Equal(0, feed.MsiRequests);
        Assert.Empty(app.InstallerLauncher.Asked);
    }

    [Fact]
    public async Task Update_now_in_the_dialog_updates_at_once_while_the_run_goes_on()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release());
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate), feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        var backup = await StartHeldPlanBackupAsync(service, app, gate);
        await OfferedAsync(app);
        app.Confirmations.Choice = ConfirmationChoice.Alternative;

        await app.OnUi(() => app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null));
        var runsAtInstall = app.Session.Live.ActiveRuns.Count;
        gate.Release();
        await backup;

        Assert.Single(app.InstallerLauncher.Asked);
        Assert.Equal(1, runsAtInstall);
        Assert.False(await app.OnUi(() => app.Settings.Updates.IsUpdatePending));
    }

    [Fact]
    public async Task With_several_runs_in_progress_the_dialog_counts_them()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(Release());
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate), feed.Setting);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = Directory.CreateDirectory(_temp.Combine("Documents")).FullName;
        await File.WriteAllTextAsync(Path.Join(source, "held.txt"), "held", Ct);
        await using var app = await TestApp.StartAsync(service);
        var first = service.Cli().RunAsync("backup", source, "--repo", "laptop");
        var second = service.Cli().RunAsync("backup", source, "--repo", "laptop");
        await app.UntilAsync(() => app.Session.Live.ActiveRuns.Count == 2, "the app sees both runs");
        await OfferedAsync(app);
        app.Confirmations.Choice = ConfirmationChoice.Cancel;

        await app.OnUi(() => app.Settings.Updates.UpdateNowCommand.ExecuteAsync(null));
        gate.Release();
        await Task.WhenAll(first, second);

        var dialog = Assert.Single(app.Confirmations.Requests);
        Assert.Equal("2 runs are in progress", dialog.Title);
        Assert.Equal(
            "Updating now stops the service, so they end as Interrupted; the next backups reuse what they already stored.",
            dialog.Text);
        Assert.Equal(("Update when they finish", "Update now", "Cancel"), (dialog.Confirm, dialog.Alternative, dialog.Cancel));
    }

    /// <summary>The plan "Docs" backs up, held at its file until <paramref name="gate"/> is released; completes when the run ends.</summary>
    private async Task<Task> StartHeldPlanBackupAsync(ServiceTestHost service, TestApp app, GatedFileSystem gate)
    {
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = Directory.CreateDirectory(_temp.Combine("Docs")).FullName;
        await File.WriteAllTextAsync(Path.Join(source, "a.txt"), "Docs", Ct);
        await File.WriteAllTextAsync(Path.Join(source, "held.txt"), "held", Ct);
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "create", "Docs", source, "--repo", "laptop")).ExitCode);
        var run = service.Cli().RunAsync("plan", "run", "Docs");
        await gate.Reached;
        await app.UntilAsync(() => app.Session.Live.ActiveRuns.Count == 1, "the app sees the run");
        return run;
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
    /// <summary>Waits until the live state has the one run's totals (its sources are counted) and returns its id.</summary>
    private static async Task<string> CountedAsync(TestApp app)
    {
        await app.UntilAsync(
            () => app.Session.Live.ActiveRuns.Values.Single().Progress?.Backup is { CountingFinished: true, Files: 1 },
            "the live state has the backup's totals");
        return await app.OnUi(() => app.Session.Live.ActiveRuns.Keys.Single());
    }

    private static FakeRelease Release() => new FakeRelease($"v{ProductVersion.Next}").Add(Msi, MsiSize).ListingAll();

    /// <summary>"Check now" found the update, and Settings offers it.</summary>
    private static async Task OfferedAsync(TestApp app)
    {
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        await app.OnUi(() => app.Settings.Updates.CheckNowCommand.ExecuteAsync(null));
        await app.UntilAsync(() => app.Settings.Updates.HasAvailableUpdate && app.Settings.Updates.UpdateNowCommand.CanExecute(null), "Settings offers the update");
    }
}
