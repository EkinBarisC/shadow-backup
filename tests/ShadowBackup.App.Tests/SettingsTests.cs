using ShadowBackup.App.Shell;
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

        Assert.Equal(ProductVersion.Core, await app.OnUi(() => app.Settings.ServiceVersion));
        Assert.Equal("Connected", await app.OnUi(() => app.Settings.ServiceStatus));
        Assert.Equal("Nothing is running", await app.OnUi(() => app.Settings.ActivitySummary));
        Assert.False(await app.OnUi(() => app.Settings.HasServiceGuidance), "Connected: no guidance, so its row takes no room.");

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
        Assert.True(await app.OnUi(() => app.Settings.HasServiceGuidance));
    }

    [Fact]
    public async Task Choosing_a_language_switches_the_app_to_it_at_once_and_keeps_it_for_the_next_start()
    {
        var settings = new MemorySettingsStore();
        await using (var app = await TestApp.StartAsync(TestApp.OptionsFor(UnservedPipe()), settings: settings))
        {
            Assert.Equal(["Windows default", "English", "Türkçe"], await app.OnUi(() => app.Settings.LanguageChoices.Select(choice => choice.Title).ToList()));
            Assert.Null(await app.OnUi(() => app.Settings.SelectedLanguage.Value));

            await app.OnUi(() => app.Settings.SelectedLanguage = app.Settings.LanguageChoices.Single(choice => choice.Value == "tr-TR"));

            Assert.Equal("tr-TR", settings.Load().Language);
            Assert.Equal(["tr-TR"], app.Language.Switches);
        }

        // The next start reads the choice (the app applies it before any window opens) and switches nothing.
        await using (var app = await TestApp.StartAsync(TestApp.OptionsFor(UnservedPipe()), settings: settings, language: AppLanguage.Turkish))
        {
            Assert.Equal("tr-TR", await app.OnUi(() => app.Settings.SelectedLanguage.Value));
            Assert.Empty(app.Language.Switches);

            await app.OnUi(() => app.Settings.SelectedLanguage = app.Settings.LanguageChoices[0]);

            Assert.Null(settings.Load().Language);
            Assert.Equal([null], app.Language.Switches);
        }
    }

    private static string UnservedPipe() => $"ShadowBackup.Tests.{Guid.NewGuid():N}";
}
