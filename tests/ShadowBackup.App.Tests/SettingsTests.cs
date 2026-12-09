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

    [Fact]
    public async Task Run_from_a_development_build_the_first_run_adds_the_users_Run_entry_and_the_switch_removes_and_adds_it()
    {
        var settings = new MemorySettingsStore();
        var signIn = new MemorySignInStore { RunsInstalled = false };
        bool initially, disabled, enabled;
        await using (var app = await TestApp.StartAsync(TestApp.OptionsFor(UnservedPipe()), settings: settings, signIn: signIn))
        {
            initially = signIn.UserRunEntry && await app.OnUi(() => app.Settings.StartAtSignIn);

            await app.OnUi(() => app.Settings.StartAtSignIn = false);
            disabled = !signIn.UserRunEntry;
            await app.OnUi(() => app.Settings.StartAtSignIn = true);
            enabled = signIn.UserRunEntry;
            await app.OnUi(() => app.Settings.StartAtSignIn = false);
        }

        // Only the first run adds it: a user who turned it off keeps it off.
        await using var again = await TestApp.StartAsync(TestApp.OptionsFor(UnservedPipe()), settings: settings, signIn: signIn);

        Assert.True(initially);
        Assert.True(disabled);
        Assert.True(enabled);
        Assert.False(signIn.UserRunEntry);
        Assert.False(await again.OnUi(() => again.Settings.StartAtSignIn));
        Assert.True(signIn.MachineEntryApproved, "A development build leaves the installed app's approval alone.");
    }

    [Fact]
    public async Task Installed_the_switch_turns_the_machine_entry_off_and_on_for_this_user_only_and_writes_no_Run_entry_of_its_own()
    {
        var settings = new MemorySettingsStore();
        var signIn = new MemorySignInStore { RunsInstalled = true };
        await using var app = await TestApp.StartAsync(TestApp.OptionsFor(UnservedPipe()), settings: settings, signIn: signIn);

        var initially = await app.OnUi(() => app.Settings.StartAtSignIn);
        await app.OnUi(() => app.Settings.StartAtSignIn = false);
        var approvedWhenOff = signIn.MachineEntryApproved;
        await app.OnUi(() => app.Settings.StartAtSignIn = true);

        Assert.True(initially, "The MSI's machine-wide entry starts the app for every user unless they turned it off.");
        Assert.False(approvedWhenOff);
        Assert.True(signIn.MachineEntryApproved);
        Assert.False(signIn.UserRunEntry);
    }

    [Fact]
    public async Task Installed_the_switch_shows_that_the_user_turned_the_machine_entry_off()
    {
        var signIn = new MemorySignInStore { RunsInstalled = true, MachineEntryApproved = false };

        await using var app = await TestApp.StartAsync(TestApp.OptionsFor(UnservedPipe()), signIn: signIn);

        Assert.False(await app.OnUi(() => app.Settings.StartAtSignIn));
        Assert.False(signIn.MachineEntryApproved, "Opening Settings changes nothing the user chose.");
    }

    [Fact]
    public async Task An_installed_app_removes_the_users_stale_Run_entry_left_by_a_development_install()
    {
        var settings = new MemorySettingsStore();
        settings.Update(s => s with { SignInEntryAdded = true });
        var signIn = new MemorySignInStore { RunsInstalled = true, UserRunEntry = true };

        await using var app = await TestApp.StartAsync(TestApp.OptionsFor(UnservedPipe()), settings: settings, signIn: signIn);

        Assert.False(signIn.UserRunEntry, "Left, the app would start twice at sign-in.");
        Assert.True(signIn.MachineEntryApproved);
        Assert.True(await app.OnUi(() => app.Settings.StartAtSignIn));
    }

    [Fact]
    public async Task About_shows_the_running_version_and_the_license_and_opens_the_license_and_the_notices()
    {
        await using var app = await TestApp.StartAsync(TestApp.OptionsFor(UnservedPipe()));

        Assert.Equal("Version 1.2.3", await app.OnUi(() => app.Settings.AboutVersion));
        Assert.Equal("MIT License", await app.OnUi(() => app.Settings.AboutLicense));
        Assert.True(await app.OnUi(() => app.Settings.HasNotices));

        await app.OnUi(() => app.Settings.OpenLicenseCommand.Execute(null));
        await app.OnUi(() => app.Settings.OpenNoticesCommand.Execute(null));

        Assert.Equal([TestApp.About.LicensePath, TestApp.About.NoticesPath!], app.Launcher.Opened);
    }

    private static string UnservedPipe() => $"ShadowBackup.Tests.{Guid.NewGuid():N}";
}
