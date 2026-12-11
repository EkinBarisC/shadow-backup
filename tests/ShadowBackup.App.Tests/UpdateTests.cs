using System.Net;

using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

/// <summary>
/// The Update check in the app, over the real service and a local fake of GitHub Releases: Home and Settings show a newer
/// release from the event feed, the tray shows one toast per version, "Check now" with its success and errors, and the
/// enabled switch that only an administrator may change.
/// </summary>
public sealed class UpdateTests
{
    // Monday 1 June 2026, 10:00 UTC.
    private static readonly DateTimeOffset June1 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Home_and_Settings_show_a_newer_release_found_by_the_service_with_its_release_notes()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.Session.Live.IsCurrent, "the app follows the feed");
        var before = await app.OnUi(() => (app.Home.HasUpdate, app.Settings.Updates.HasAvailableUpdate, app.Settings.Updates.LastCheck));

        await new Updates.UpdatesClient(service.CreateChannel()).CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: Ct);
        await app.UntilAsync(() => app.Home.HasUpdate, "Home shows the update");

        Assert.Equal((false, false, "Not checked yet"), before);
        Assert.Equal($"Version {ProductVersion.Next} is available", await app.OnUi(() => app.Home.UpdateText));
        Assert.Equal(FakeGitHubReleases.ReleasePageUrl($"v{ProductVersion.Next}"), (await app.OnUi(() => app.Home.ReleaseNotesUrl))?.ToString());
        Assert.True(await app.OnUi(() => app.Settings.Updates.HasAvailableUpdate));
        Assert.Equal($"Version {ProductVersion.Next} is available", await app.OnUi(() => app.Settings.Updates.AvailableUpdate));
        Assert.Equal(FakeGitHubReleases.ReleasePageUrl($"v{ProductVersion.Next}"), (await app.OnUi(() => app.Settings.Updates.ReleaseNotesUrl))?.ToString());
        Assert.Equal(ProductVersion.Core, await app.OnUi(() => app.Settings.Updates.InstalledVersion));
        Assert.StartsWith("Last checked ", await app.OnUi(() => app.Settings.Updates.LastCheck), StringComparison.Ordinal);
        Assert.False(await app.OnUi(() => app.Settings.Updates.HasUpdateError));
        Assert.True(await app.OnUi(() => app.Settings.Updates.UpdateCheckEnabled));

        // An update is news, not a problem: the protection status does not change for it.
        Assert.NotEqual(ProtectionStatus.NeedsAttention, await app.OnUi(() => app.Home.Status));
    }

    [Fact]
    public async Task The_tray_shows_one_toast_per_new_version_whose_button_opens_Settings()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await ScheduledService.StartAsync(June1, TimeZoneInfo.Utc, settings: feed.Setting);
        var settings = new MemorySettingsStore();
        await using (var app = await TestApp.StartAsync(service.Host, settings: settings))
        {
            await app.UntilAsync(() => app.Session.Live.IsCurrent, "the app follows the feed");
            await service.AdvanceAsync(TimeSpan.FromMinutes(5));
            await app.UntilAsync(() => app.Notifications.Shown.Count == 1, "the update is told");

            // Found again the next day: no second toast.
            await service.AdvanceAsync(TimeSpan.FromDays(1));
            await app.UntilAsync(() => app.Session.Live.Update?.LastCheckedAt?.ToDateTimeOffset() > June1.AddDays(1), "the next day's check is seen");
            await Task.Delay(200, Ct);

            var toast = Assert.Single(app.Notifications.Shown);
            Assert.Equal($"Shadow Backup {ProductVersion.Next} is available", toast.Title);
            Assert.Equal("See what's new and how to update in Settings.", toast.Body);
            var button = Assert.Single(toast.Buttons);
            Assert.Equal("Open Settings", button.Text);
            await app.OnUi(() => app.Notifications.Click(button));
            Assert.Equal(PageKind.Settings, await app.OnUi(() => app.Shell.CurrentPage));
        }

        // The app starts again (the next sign-in): the version it told about is not told again, a newer one is.
        await using (var app = await TestApp.StartAsync(service.Host, settings: settings))
        {
            await app.UntilAsync(() => app.Session.Live.Update?.Available is not null, "the app knows the update");
            feed.Publish(FakeRelease.Stable(ProductVersion.AfterNext));
            await service.AdvanceAsync(TimeSpan.FromDays(1));
            await app.UntilAsync(() => app.Notifications.Shown.Count == 1, "the newer update is told");
            await Task.Delay(200, Ct);

            Assert.Equal($"Shadow Backup {ProductVersion.AfterNext} is available", Assert.Single(app.Notifications.Shown).Title);
        }
    }

    [Fact]
    public async Task No_update_toast_when_the_user_turned_them_off()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.Session.Live.IsCurrent, "the app follows the feed");

        Assert.True(await app.OnUi(() => app.Settings.NotifyUpdateAvailable));
        await app.OnUi(() => app.Settings.NotifyUpdateAvailable = false);
        await new Updates.UpdatesClient(service.CreateChannel()).CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: Ct);
        await app.UntilAsync(() => app.Home.HasUpdate, "the update is known");
        await Task.Delay(200, Ct);

        Assert.Empty(app.Notifications.Shown);
        Assert.False(app.SettingsStore.Load().Notifications.UpdateAvailable);
    }

    [Fact]
    public async Task Check_now_shows_the_result_and_then_that_the_next_one_must_wait_a_minute()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        await app.UntilStateAsync(ServiceConnectionState.Connected);

        await app.OnUi(() => app.Settings.Updates.CheckNowCommand.ExecuteAsync(null));
        var checkedNow = await app.OnUi(() => (app.Settings.Updates.AvailableUpdate, app.Settings.Updates.CheckNowError, app.Settings.Updates.HasUpdateError));
        await app.OnUi(() => app.Settings.Updates.CheckNowCommand.ExecuteAsync(null));

        Assert.Equal(($"Version {ProductVersion.Next} is available", string.Empty, false), checkedNow);
        Assert.Equal("The service checked for updates less than a minute ago. Try again in a minute.", await app.OnUi(() => app.Settings.Updates.CheckNowError));
        Assert.Equal(1, feed.LatestReleaseRequests);
    }

    [Fact]
    public async Task Check_now_shows_why_the_check_failed()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.FailWith(HttpStatusCode.Forbidden);
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        await app.UntilStateAsync(ServiceConnectionState.Connected);

        await app.OnUi(() => app.Settings.Updates.CheckNowCommand.ExecuteAsync(null));

        Assert.True(await app.OnUi(() => app.Settings.Updates.HasUpdateError));
        Assert.Equal(
            "GitHub refused the update check for now (HTTP 403, its rate limit). It is tried again tomorrow.",
            await app.OnUi(() => app.Settings.Updates.UpdateError));
        Assert.StartsWith("Last checked ", await app.OnUi(() => app.Settings.Updates.LastCheck), StringComparison.Ordinal);
        Assert.False(await app.OnUi(() => app.Settings.Updates.HasAvailableUpdate));
    }

    [Fact]
    public async Task The_update_check_switch_is_for_administrators_and_a_standard_user_sees_why()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var feed = await FakeGitHubReleases.StartAsync();
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.Session.Live.IsCurrent && app.Session.Status is not null, "the app knows the service");

        Assert.True(await app.OnUi(() => app.Settings.Updates.UpdateCheckEnabled));
        Assert.False(await app.OnUi(() => app.Settings.Updates.CanChangeUpdateCheck));
        Assert.Equal("Only an administrator can turn the update check on or off.", await app.OnUi(() => app.Settings.Updates.UpdateCheckAdministratorNote));
    }

    [Fact]
    public async Task An_administrator_turns_the_update_check_off_and_the_status_follows()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.Session.Live.IsCurrent && app.Session.Status is not null, "the app knows the service");
        await app.OnUi(() => app.Settings.Updates.CheckNowCommand.ExecuteAsync(null));

        Assert.True(await app.OnUi(() => app.Settings.Updates.CanChangeUpdateCheck));
        Assert.Empty(await app.OnUi(() => app.Settings.Updates.UpdateCheckAdministratorNote));
        await app.OnUi(() => app.Settings.Updates.UpdateCheckEnabled = false);
        await app.UntilAsync(() => app.Session.Live.Update?.Enabled == false, "the service turned checking off");

        Assert.False((await new Updates.UpdatesClient(service.CreateChannel()).GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct)).Enabled);
        Assert.Equal("The update check is off", await app.OnUi(() => app.Settings.Updates.LastCheck));
        Assert.False(await app.OnUi(() => app.Settings.Updates.HasAvailableUpdate));
        Assert.False(await app.OnUi(() => app.Home.HasUpdate));
    }
}
