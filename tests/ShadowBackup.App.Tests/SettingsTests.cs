using ShadowBackup.App.Tests.Harness;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

public sealed class SettingsTests
{
    [Fact]
    public async Task Settings_shows_the_service_version_its_status_and_whether_the_caller_is_an_administrator()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);

        await app.UntilStateAsync(ServiceConnectionState.Connected);

        Assert.Equal("0.1.0", await app.OnUi(() => app.Settings.ServiceVersion));
        Assert.Equal("Connected", await app.OnUi(() => app.Settings.ServiceStatus));
        Assert.Equal("Nothing is running", await app.OnUi(() => app.Settings.ActivitySummary));

        // Each CI leg asserts its own role: elevated, the caller is an administrator to the service; standard, it is not.
        Assert.Equal(Elevation.IsElevated, await app.OnUi(() => app.Settings.IsAdministrator));
        Assert.Equal(
            Elevation.IsElevated ? "You are an administrator to the service" : "You are a standard user of the service",
            await app.OnUi(() => app.Settings.Role));
    }

    [Fact]
    public async Task Settings_shows_nothing_known_about_the_service_before_it_is_reached()
    {
        await using var app = await TestApp.StartAsync(TestApp.OptionsFor(UnservedPipe()) with
        {
            QueryInstalledService = () => InstalledServiceState.Stopped,
        });

        await app.UntilStateAsync(ServiceConnectionState.NotRunning);

        Assert.Equal("Unknown", await app.OnUi(() => app.Settings.ServiceVersion));
        Assert.Equal("The Shadow Backup service is not running", await app.OnUi(() => app.Settings.ServiceStatus));
        Assert.Null(await app.OnUi(() => app.Settings.IsAdministrator));
    }

    private static string UnservedPipe() => $"ShadowBackup.Tests.{Guid.NewGuid():N}";
}
