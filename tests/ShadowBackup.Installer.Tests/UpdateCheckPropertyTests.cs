namespace ShadowBackup.Installer.Tests;

/// <summary>
/// The MSI property <c>UPDATECHECK=0</c> (ADR 0017): a scripted first install on a PC that must make no outbound requests
/// turns the service's update check off; an upgrade keeps whatever the PC had, with or without the property.
/// </summary>
[Collection(OneProductAtATime.Name)]
public sealed class UpdateCheckPropertyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UPDATECHECK_0_on_a_first_install_turns_the_update_check_off()
    {
        var msi = InstallerUnderTest.RequireMsi();
        try
        {
            InstallerUnderTest.Install(msi, "UPDATECHECK=0").AssertSucceeded();

            Assert.Equal("off", await UpdateCheckAsync());
        }
        finally
        {
            await TurnUpdateCheckOnAsync();
            InstallerUnderTest.UninstallAny(msi);
        }
    }

    [Fact]
    public async Task A_first_install_without_the_property_checks_for_updates()
    {
        var msi = InstallerUnderTest.RequireMsi();
        try
        {
            InstallerUnderTest.Install(msi).AssertSucceeded();

            Assert.StartsWith("checked daily", await UpdateCheckAsync(), StringComparison.Ordinal);
        }
        finally
        {
            InstallerUnderTest.UninstallAny(msi);
        }
    }

    [Fact]
    public async Task An_upgrade_without_the_property_keeps_the_update_check_off()
    {
        var (newer, older) = InstallerUnderTest.RequireOlderMsi();
        try
        {
            InstallerUnderTest.Install(older, "UPDATECHECK=0").AssertSucceeded();
            Assert.Equal("off", await UpdateCheckAsync());

            InstallerUnderTest.Install(newer).AssertSucceeded();

            Assert.Equal("off", await UpdateCheckAsync());
        }
        finally
        {
            await TurnUpdateCheckOnAsync();
            InstallerUnderTest.UninstallAny(newer, older);
        }
    }

    [Fact]
    public async Task An_upgrade_with_UPDATECHECK_0_keeps_the_update_check_on()
    {
        var (newer, older) = InstallerUnderTest.RequireOlderMsi();
        try
        {
            InstallerUnderTest.Install(older).AssertSucceeded();
            Assert.StartsWith("checked daily", await UpdateCheckAsync(), StringComparison.Ordinal);

            InstallerUnderTest.Install(newer, "UPDATECHECK=0").AssertSucceeded();

            Assert.StartsWith("checked daily", await UpdateCheckAsync(), StringComparison.Ordinal);
        }
        finally
        {
            await TurnUpdateCheckOnAsync();
            InstallerUnderTest.UninstallAny(newer, older);
        }
    }

    /// <summary>The "Updates:" line of the installed CLI's <c>service status</c>, once the installed service answers.</summary>
    private static async Task<string> UpdateCheckAsync()
    {
        var status = await InstalledProduct.WaitForServiceAsync(Ct);
        Assert.True(status.ExitCode == 0, status.ToString());
        var line = status.Output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("Updates:", StringComparison.Ordinal));
        Assert.True(line is not null, status.ToString());
        return line["Updates:".Length..].Trim();
    }

    /// <summary>
    /// The update check on again, as it is by default (the state folder outlives an uninstall, so a test that turned it off
    /// would leave it off for the next); nothing when the product is not installed.
    /// </summary>
    private static async Task TurnUpdateCheckOnAsync()
    {
        if (File.Exists(InstalledProduct.CliExe))
        {
            await InstalledProduct.Cli().RunAsync(Ct, "service", "update-check", "on");
        }
    }
}
