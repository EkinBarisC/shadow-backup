using ShadowBackup.App.Tests.Harness;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

public sealed class ReconnectionTests
{
    /// <summary>
    /// Longer than any UI work item takes, far shorter than one connection attempt (500 ms in <see cref="TestApp"/>): a
    /// connection attempt on the UI thread would show.
    /// </summary>
    private static readonly TimeSpan UiBudget = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task Stopping_and_starting_the_service_makes_the_app_reconnect_on_its_own_without_blocking_the_UI_thread()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);
        await app.UntilStateAsync(ServiceConnectionState.Connected);

        await service.StopAsync();
        await app.UntilAsync(() => app.Shell.IsConnectionProblem, "the app notices the service is gone");
        Assert.Equal("The Shadow Backup service does not answer", await app.OnUi(() => app.Shell.ConnectionTitle));
        Assert.Equal("Unknown", await app.OnUi(() => app.Settings.ServiceVersion));

        await service.StartAgainAsync();
        await app.UntilStateAsync(ServiceConnectionState.Connected);

        Assert.False(await app.OnUi(() => app.Shell.ShowsConnectionBanner));
        Assert.Equal(ProductVersion.Core, await app.OnUi(() => app.Settings.ServiceVersion));
        Assert.True(app.Ui.LongestWorkItem < UiBudget, $"The UI thread was blocked for {app.Ui.LongestWorkItem.TotalMilliseconds:0} ms.");
    }

    [Fact]
    public async Task The_app_starts_without_the_service_and_connects_when_it_starts()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.StopAsync();
        await using var app = await TestApp.StartAsync(service);

        Assert.True(await app.OnUi(() => app.Shell.ShowsConnectionBanner));
        await app.UntilAsync(() => app.Shell.IsConnectionProblem, "the app finds no service");

        await service.StartAgainAsync();
        await app.UntilStateAsync(ServiceConnectionState.Connected);

        Assert.True(app.Ui.LongestWorkItem < UiBudget, $"The UI thread was blocked for {app.Ui.LongestWorkItem.TotalMilliseconds:0} ms.");
    }

    [Fact]
    public async Task State_changes_reach_the_ViewModels_on_the_UI_thread()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.StopAsync();
        await using var app = await TestApp.StartAsync(service);
        var raisedOnUi = new List<bool>();
        await app.OnUi(() => app.Shell.PropertyChanged += (_, _) => raisedOnUi.Add(app.Ui.IsCurrent));

        await service.StartAgainAsync();
        await app.UntilStateAsync(ServiceConnectionState.Connected);

        Assert.NotEmpty(await app.OnUi(() => raisedOnUi.ToList()));
        Assert.All(await app.OnUi(() => raisedOnUi.ToList()), Assert.True);
    }
}
