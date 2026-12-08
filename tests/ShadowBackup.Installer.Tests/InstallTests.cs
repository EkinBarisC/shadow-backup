using System.ServiceProcess;

namespace ShadowBackup.Installer.Tests;

/// <summary>
/// Installs the MSI once (silently, as a script would) for the class, and uninstalls it afterwards, so the next class
/// starts from a machine without the product.
/// </summary>
public sealed class ProductInstalled : IAsyncLifetime
{
    internal MsiexecResult? Install { get; private set; }

    public ValueTask InitializeAsync()
    {
        if (InstallerUnderTest.CanRun)
        {
            Install = InstallerUnderTest.Install(InstallerUnderTest.Msi!);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (Install is not null)
        {
            InstallerUnderTest.Uninstall(InstallerUnderTest.Msi!).AssertSucceeded();
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>What one silent install of the MSI puts on the machine, and that the installed CLI and service work.</summary>
[Collection(OneProductAtATime.Name)]
public sealed class InstallTests(ProductInstalled product) : IClassFixture<ProductInstalled>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireInstalled()
    {
        InstallerUnderTest.RequireMsi();
        product.Install!.AssertSucceeded();
    }

    [Fact]
    public void The_service_runs_as_LocalSystem_starting_automatically_and_restarting_after_a_crash()
    {
        RequireInstalled();

        using var service = new ServiceController(InstalledProduct.ServiceName);
        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromMinutes(1));
        Assert.Equal(ServiceStartMode.Automatic, service.StartType);
        using var key = InstalledProduct.ServiceKey()!;
        Assert.Equal("LocalSystem", key.GetValue("ObjectName") as string, ignoreCase: true);
        Assert.Equal(InstalledProduct.ServiceExe, (key.GetValue("ImagePath") as string)?.Trim('"'), ignoreCase: true);
        var (reset, actions) = InstalledProduct.FailureActions() ?? throw new Xunit.Sdk.XunitException("The service has no recovery actions.");
        Assert.Equal(TimeSpan.FromDays(1), reset);
        const int Restart = 1; // SC_ACTION_RESTART
        Assert.Equal([(Restart, TimeSpan.FromMinutes(1)), (Restart, TimeSpan.FromMinutes(1)), (Restart, TimeSpan.FromMinutes(5))], actions);
    }

    [Fact]
    public void The_installing_account_is_a_member_of_Shadow_Backup_Users()
    {
        RequireInstalled();

        var members = InstalledProduct.GroupMembers();

        Assert.NotNull(members);
        Assert.Contains(InstalledProduct.CurrentUser, members);
    }

    [Fact]
    public void The_Shadow_Backup_event_source_is_registered()
    {
        RequireInstalled();

        Assert.True(InstalledProduct.EventSourceExists());
    }

    [Fact]
    public void The_CLI_folder_is_on_the_machine_PATH()
    {
        RequireInstalled();

        Assert.Contains(InstalledProduct.CliFolder, InstalledProduct.MachinePath(), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_service_app_and_CLI_are_installed_in_their_own_folders_under_Program_Files_with_a_Start_menu_shortcut()
    {
        RequireInstalled();

        Assert.True(File.Exists(InstalledProduct.ServiceExe), InstalledProduct.ServiceExe);
        Assert.True(File.Exists(InstalledProduct.AppExe), InstalledProduct.AppExe);
        Assert.True(File.Exists(InstalledProduct.CliExe), InstalledProduct.CliExe);
        Assert.True(File.Exists(InstalledProduct.StartMenuShortcut), InstalledProduct.StartMenuShortcut);
    }

    [Fact]
    public void Every_users_sign_in_starts_the_installed_app_in_the_tray_through_one_machine_wide_Run_value()
    {
        RequireInstalled();

        Assert.Equal($"\"{InstalledProduct.AppExe}\" --tray", InstalledProduct.MachineRunCommand(), ignoreCase: true);
    }

    [Fact]
    public void The_MIT_license_and_the_third_party_notices_are_installed_beside_the_app()
    {
        RequireInstalled();

        Assert.StartsWith("MIT License", File.ReadAllText(InstalledProduct.AppLicense), StringComparison.Ordinal);
        var notices = File.ReadAllText(InstalledProduct.AppNotices);
        // A package of each payload (the service's, the CLI's, the app's), and the runtimes they carry.
        string[] packages = ["Microsoft.EntityFrameworkCore ", "System.CommandLine ", "Microsoft.WindowsAppSDK ", "NSec.Cryptography ", "Microsoft.NETCore.App.Runtime.", "Microsoft.AspNetCore.App.Runtime."];
        foreach (var package in packages)
        {
            Assert.Contains(package, notices, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_service_app_and_CLI_each_carry_their_own_NET_runtime_and_the_app_its_Windows_App_SDK()
    {
        RequireInstalled();

        // Self-contained: the runtime config lists the frameworks it includes rather than ones to find on the PC.
        string[] executables = [InstalledProduct.ServiceExe, InstalledProduct.AppExe, InstalledProduct.CliExe];
        foreach (var exe in executables)
        {
            var folder = Path.GetDirectoryName(exe)!;
            var config = File.ReadAllText(Path.ChangeExtension(exe, ".runtimeconfig.json"));
            Assert.Contains("\"includedFrameworks\"", config, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Join(folder, "coreclr.dll")), $"{folder} has no coreclr.dll.");
        }

        Assert.True(File.Exists(Path.Join(Path.GetDirectoryName(InstalledProduct.AppExe)!, "Microsoft.WindowsAppRuntime.dll")));
    }

    [Fact]
    public void Settings_Apps_lists_Shadow_Backup_once_with_its_version_publisher_and_icon_and_no_Modify()
    {
        RequireInstalled();

        var entry = Assert.Single(InstalledProduct.AppsEntries());

        Assert.Equal(ProductVersion.Core, entry.DisplayVersion);
        Assert.Equal("Ekin Barış Çakır", entry.Publisher);
        Assert.True(entry.Icon is not null && File.Exists(entry.Icon), $"Settings > Apps has no icon for Shadow Backup ({entry.Icon}).");
        Assert.True(entry.NoModify);
    }

    [Fact]
    public async Task The_installed_CLI_reaches_the_installed_service_and_backs_up_and_restores_byte_for_byte()
    {
        RequireInstalled();
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Join(source, "sub"));
        var data = new byte[700_000];
        new Random(7).NextBytes(data);
        await File.WriteAllBytesAsync(Path.Join(source, "sub", "data.bin"), data, Ct);
        await File.WriteAllTextAsync(Path.Join(source, "a.txt"), "alpha", Ct);
        var name = $"smoke{Guid.NewGuid():N}"[..13];
        var cli = InstalledProduct.Cli().WithPassword("installer smoke test");

        var status = await InstalledProduct.WaitForServiceAsync(Ct);
        Assert.True(status.ExitCode == 0, status.ToString());
        Assert.Matches($@"Version:\s+{System.Text.RegularExpressions.Regex.Escape(ProductVersion.Core)}\b", status.Output);

        var repo = await cli.RunAsync(Ct, "repo", "add", temp.Combine("repo"), "--name", name, "--init");
        Assert.True(repo.ExitCode == 0, repo.ToString());
        var plan = await cli.RunAsync(Ct, "plan", "create", name, source, "--repo", name);
        Assert.True(plan.ExitCode == 0, plan.ToString());
        var backup = await cli.RunAsync(Ct, "plan", "run", name);
        Assert.True(backup.ExitCode == 0, backup.ToString());
        var snapshot = System.Text.RegularExpressions.Regex.Match(backup.Output, "Snapshot ([0-9a-f]{64}) saved").Groups[1].Value;
        Assert.NotEmpty(snapshot);
        var restore = await cli.RunAsync(Ct, "restore", snapshot, "--repo", name, "--target", temp.Combine("restored"));
        Assert.True(restore.ExitCode == 0, restore.ToString());

        Assert.Equal(data, await File.ReadAllBytesAsync(temp.Combine("restored", "Documents", "sub", "data.bin"), Ct));
        Assert.Equal("alpha", await File.ReadAllTextAsync(temp.Combine("restored", "Documents", "a.txt"), Ct));
    }
}
