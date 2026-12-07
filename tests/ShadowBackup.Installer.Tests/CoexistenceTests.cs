using System.Diagnostics;

namespace ShadowBackup.Installer.Tests;

/// <summary>The MSI never fights a development install (scripts\dev-setup.ps1) over the ShadowBackup service.</summary>
[Collection(OneProductAtATime.Name)]
public sealed class CoexistenceTests
{
    [Fact]
    public void The_MSI_refuses_when_a_ShadowBackup_service_it_did_not_install_exists_naming_the_dev_scripts_uninstall_flag()
    {
        var msi = InstallerUnderTest.RequireMsi();
        Assert.False(InstalledProduct.ServiceExists, "A ShadowBackup service already exists before the test.");

        // A stand-in for the dev install's service: registered, never started.
        Sc("create", InstalledProduct.ServiceName, "binPath=", Path.Combine(Environment.SystemDirectory, "svchost.exe"), "start=", "demand");
        try
        {
            var install = InstallerUnderTest.Install(msi);

            Assert.False(install.Succeeded, "The MSI installed over a foreign ShadowBackup service.");
            Assert.Contains(@"scripts\dev-setup.ps1 -Uninstall", install.Log, StringComparison.Ordinal);
            Assert.Empty(InstalledProduct.AppsEntries());
            Assert.False(File.Exists(InstalledProduct.ServiceExe), "The MSI copied files before refusing.");
        }
        finally
        {
            Sc("delete", InstalledProduct.ServiceName);
        }
    }

    private static void Sc(params string[] arguments)
    {
        var start = new ProcessStartInfo("sc.exe") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"sc {string.Join(' ', arguments)} failed ({process.ExitCode}): {output}");
    }
}
