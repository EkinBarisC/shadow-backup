using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

public sealed class ShellTests
{
    [Fact]
    public async Task The_shell_navigates_between_the_M3_screens_and_starts_on_Home()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);

        Assert.Equal(
            ["Home", "Plans", "Repositories", "Restore", "Activity", "Settings"],
            await app.OnUi(() => app.Shell.Pages.Select(page => page.Title).ToList()));
        Assert.Equal(PageKind.Home, await app.OnUi(() => app.Shell.CurrentPage));

        await app.OnUi(() => app.Shell.CurrentPage = PageKind.Settings);

        Assert.Equal(PageKind.Settings, await app.OnUi(() => app.Shell.CurrentPage));
    }

    [Fact]
    public async Task A_test_notification_is_shown_and_clicking_it_opens_Settings_and_says_it_reached_the_app()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);
        await app.UntilStateAsync(ServiceConnectionState.Connected);

        await app.OnUi(() => app.Settings.SendTestNotificationCommand.Execute(null));

        var toast = Assert.Single(app.Notifications.Shown);
        Assert.Equal("Shadow Backup notifications work", toast.Title);
        Assert.Equal("Test notification sent. Click it to check that it opens the app.", await app.OnUi(() => app.Settings.TestNotificationResult));

        await app.OnUi(() => app.Notifications.Click(toast));

        Assert.Equal(PageKind.Settings, await app.OnUi(() => app.Shell.CurrentPage));
        Assert.Equal("The test notification reached the app.", await app.OnUi(() => app.Settings.TestNotificationResult));
    }

    [Fact]
    public async Task Launching_the_app_from_a_toast_opens_the_screen_it_names_and_ignores_unknown_arguments()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);

        // The arguments a toast click hands to an app that was not running.
        await app.OnUi(() => app.Shell.Activate(new AppActivation(PageKind.Activity).ToString()));
        Assert.Equal(PageKind.Activity, await app.OnUi(() => app.Shell.CurrentPage));

        await app.OnUi(() => app.Shell.Activate("page=Nowhere"));
        await app.OnUi(() => app.Shell.Activate(string.Empty));
        Assert.Equal(PageKind.Activity, await app.OnUi(() => app.Shell.CurrentPage));
    }
}
