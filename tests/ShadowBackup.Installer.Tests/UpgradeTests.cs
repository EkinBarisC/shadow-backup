using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShadowBackup.Installer.Tests;

/// <summary>
/// Upgrades from an older MSI of the same product (built from the same source with a lower version) to the MSI under
/// test: in place, keeping everything the user has; a backup running at the time ends Interrupted; and the older MSI
/// refuses to install over the newer one.
/// </summary>
[Collection(OneProductAtATime.Name)]
public sealed partial class UpgradeTests
{
    private const string Password = "installer upgrade test";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_newer_MSI_upgrades_in_place_keeping_plans_repositories_keys_history_group_and_sign_in_choice()
    {
        var (newer, older) = InstallerUnderTest.RequireOlderMsi();
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        var name = $"upg{Guid.NewGuid():N}"[..11];
        var cli = InstalledProduct.Cli().WithPassword(Password);
        var signInChoice = InstalledProduct.UserSignInChoice;
        try
        {
            InstallerUnderTest.Install(older).AssertSucceeded();
            var oldVersion = await ServiceVersionAsync();
            Assert.NotEqual(ProductVersion.Core, oldVersion);
            await SucceedsAsync(cli, "repo", "add", temp.Combine("repo"), "--name", name, "--init");
            await SucceedsAsync(cli, "plan", "create", name, source, "--repo", name);
            await SucceedsAsync(cli, "plan", "run", name);
            // The user turned the app off at their sign-in (in the app's Settings, or Task Manager).
            var turnedOff = new byte[12];
            turnedOff[0] = 0x03;
            InstalledProduct.UserSignInChoice = turnedOff;

            var upgrade = InstallerUnderTest.Install(newer);

            upgrade.AssertSucceeded();
            Assert.Equal(ProductVersion.Core, await ServiceVersionAsync());
            var entry = Assert.Single(InstalledProduct.AppsEntries());
            Assert.Equal(ProductVersion.Core, entry.DisplayVersion);
            Assert.Contains(name, (await SucceedsAsync(cli, "repo", "list")).Output, StringComparison.Ordinal);
            Assert.Contains(name, (await SucceedsAsync(cli, "plan", "list")).Output, StringComparison.Ordinal);
            Assert.Equal(["succeeded"], await BackupStatusesAsync(name));
            // The stored key came along: the plan backs up again without a password.
            await SucceedsAsync(InstalledProduct.Cli(), "plan", "run", name);
            Assert.Equal(["succeeded", "succeeded"], await BackupStatusesAsync(name));
            Assert.Contains(InstalledProduct.CurrentUser, InstalledProduct.GroupMembers() ?? []);
            Assert.Equal(turnedOff, InstalledProduct.UserSignInChoice);
            Assert.Equal($"\"{InstalledProduct.AppExe}\" --tray", InstalledProduct.MachineRunCommand(), ignoreCase: true);
        }
        finally
        {
            InstallerUnderTest.UninstallAny(newer, older);
            InstalledProduct.UserSignInChoice = signInChoice;
        }
    }

    [Fact]
    public async Task An_upgrade_during_a_backup_ends_it_Interrupted_and_the_next_backup_succeeds()
    {
        var (newer, older) = InstallerUnderTest.RequireOlderMsi();
        using var temp = new TempDirectory();
        var source = temp.Combine("Large");
        await WriteLargeSourceAsync(source);
        var name = $"intr{Guid.NewGuid():N}"[..12];
        var cli = InstalledProduct.Cli().WithPassword(Password);
        try
        {
            InstallerUnderTest.Install(older).AssertSucceeded();
            await ServiceVersionAsync();
            await SucceedsAsync(cli, "repo", "add", temp.Combine("repo"), "--name", name, "--init");
            await SucceedsAsync(cli, "plan", "create", name, source, "--repo", name);
            // Read the newer MSI once beforehand (the antivirus scans it, the file cache holds it), so the upgrade reaches
            // the service stop sooner once the backup runs.
            _ = await File.ReadAllBytesAsync(newer, Ct);
            var backup = cli.RunAsync(Ct, "plan", "run", name);
            var backupStarted = DateTime.Now;
            // Under way: the backup has stored some of its data (the run history lists runs once they end).
            var deadline = DateTime.UtcNow + TestPatience.ServiceAction;
            while (Size(temp.Combine("repo")) < 256L * 1024 * 1024)
            {
                Assert.False(backup.IsCompleted, $"The backup ended before the upgrade: {await backup}");
                Assert.True(DateTime.UtcNow < deadline, "The backup did not start.");
                await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
            }

            var upgradeStarted = DateTime.Now;
            var upgrade = InstallerUnderTest.Install(newer);
            var followed = await backup;

            upgrade.AssertSucceeded();
            Assert.Equal(ProductVersion.Core, await ServiceVersionAsync());
            Assert.True(
                followed.ExitCode != 0,
                $"The backup (started {backupStarted:HH:mm:ss}) finished before the upgrade (started {upgradeStarted:HH:mm:ss}) stopped the service: {followed}{Environment.NewLine}{ActionTimes(upgrade)}");
            Assert.Equal(["interrupted"], await BackupStatusesAsync(name));
            await SucceedsAsync(InstalledProduct.Cli(), "plan", "run", name);
            Assert.Equal(["succeeded", "interrupted"], await BackupStatusesAsync(name));
        }
        finally
        {
            InstallerUnderTest.UninstallAny(newer, older);
        }
    }

    [Fact]
    public async Task The_older_MSI_refuses_to_install_over_the_newer_one_with_the_downgrade_message()
    {
        var (newer, older) = InstallerUnderTest.RequireOlderMsi();
        try
        {
            InstallerUnderTest.Install(newer).AssertSucceeded();

            var downgrade = InstallerUnderTest.Install(older);

            Assert.False(downgrade.Succeeded, "The older MSI installed over the newer one.");
            Assert.Contains("A newer version of Shadow Backup is already installed.", downgrade.Log, StringComparison.Ordinal);
            var entry = Assert.Single(InstalledProduct.AppsEntries());
            Assert.Equal(ProductVersion.Core, entry.DisplayVersion);
            Assert.Equal(ProductVersion.Core, await ServiceVersionAsync());
        }
        finally
        {
            InstallerUnderTest.UninstallAny(newer, older);
        }
    }

    /// <summary>When msiexec started each action of <paramref name="result"/> (its log's "Action start" lines).</summary>
    private static string ActionTimes(MsiexecResult result) =>
        string.Join(Environment.NewLine, result.Log.Split('\n').Where(line => line.StartsWith("Action start", StringComparison.Ordinal)).Select(line => line.TrimEnd()));

    /// <summary>The bytes in the files under <paramref name="folder"/> (0 before it exists).</summary>
    private static long Size(string folder) => Directory.Exists(folder)
        ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file =>
        {
            try
            {
                return file.Length;
            }
            catch (FileNotFoundException)
            {
                return 0;
            }
        })
        : 0;

    /// <summary>
    /// A source large enough that its first backup is still running when the upgrade stops the service: 8 GiB of data
    /// that neither compresses nor deduplicates (the CI runners back up 3 GiB in 20 to 30 seconds).
    /// </summary>
    private static async Task WriteLargeSourceAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var buffer = new byte[64 * 1024 * 1024];
        for (var i = 0; i < 128; i++)
        {
            new Random(i).NextBytes(buffer);
            await File.WriteAllBytesAsync(Path.Combine(folder, $"part{i:D2}.bin"), buffer, Ct);
        }
    }

    /// <summary>The version the installed service reports, once it answers.</summary>
    private static async Task<string> ServiceVersionAsync()
    {
        var status = await InstalledProduct.WaitForServiceAsync(Ct);
        Assert.True(status.ExitCode == 0, status.ToString());
        var version = VersionLine().Match(status.Output);
        Assert.True(version.Success, status.ToString());
        return version.Groups[1].Value;
    }

    /// <summary>The statuses of the backups of plan <paramref name="plan"/>, newest first, as the CLI lists them.</summary>
    private static async Task<List<string>> BackupStatusesAsync(string plan)
    {
        var runs = await SucceedsAsync(InstalledProduct.Cli(), "runs", "--plan", plan, "--kind", "backup", "--json");
        using var json = JsonDocument.Parse(runs.Output);
        return [.. json.RootElement.EnumerateArray().Select(run => run.GetProperty("status").GetString()!)];
    }

    private static async Task<CliResult> SucceedsAsync(InstalledCli cli, params string[] arguments)
    {
        var result = await cli.RunAsync(Ct, arguments);
        Assert.True(result.ExitCode == 0, $"shadow-backup {string.Join(' ', arguments)}: {result}");
        return result;
    }

    [GeneratedRegex(@"Version:\s+(\d+\.\d+\.\d+)\b")]
    private static partial Regex VersionLine();
}
