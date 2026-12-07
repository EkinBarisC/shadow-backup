namespace ShadowBackup.Installer.Tests;

/// <summary>
/// Uninstall removes the program and keeps what is the user's (state, logs, group, repositories), so a reinstall picks
/// up where the user left off.
/// </summary>
[Collection(OneProductAtATime.Name)]
public sealed class UninstallTests
{
    private const string Password = "installer uninstall test";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Uninstall_removes_the_program_and_keeps_state_logs_group_and_repositories_which_a_reinstall_finds_again()
    {
        var msi = InstallerUnderTest.RequireMsi();
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        var repository = temp.Combine("repo");
        var name = $"keep{Guid.NewGuid():N}"[..12];
        var cli = InstalledProduct.Cli().WithPassword(Password);

        InstallerUnderTest.Install(msi).AssertSucceeded();
        var reinstalled = false;
        try
        {
            var status = await InstalledProduct.WaitForServiceAsync(Ct);
            Assert.True(status.ExitCode == 0, status.ToString());
            Assert.NotNull(InstalledProduct.MachineRunCommand());
            await SucceedsAsync(cli, "repo", "add", repository, "--name", name, "--init");
            await SucceedsAsync(cli, "plan", "create", name, source, "--repo", name);
            await SucceedsAsync(cli, "plan", "run", name);

            InstallerUnderTest.Uninstall(msi).AssertSucceeded();

            Assert.False(InstalledProduct.ServiceExists, "The service is still registered.");
            Assert.False(Directory.Exists(InstalledProduct.InstallFolder), $"{InstalledProduct.InstallFolder} is still there.");
            Assert.DoesNotContain(InstalledProduct.CliFolder, InstalledProduct.MachinePath(), StringComparer.OrdinalIgnoreCase);
            Assert.False(File.Exists(InstalledProduct.StartMenuShortcut), "The Start menu shortcut is still there.");
            Assert.Null(InstalledProduct.MachineRunCommand());
            Assert.False(InstalledProduct.EventSourceExists(), "The event source is still registered.");
            Assert.Empty(InstalledProduct.AppsEntries());

            Assert.True(File.Exists(Path.Combine(InstalledProduct.StateFolder, "state.db")), "The state database is gone.");
            Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(InstalledProduct.StateFolder, "logs")));
            Assert.Contains(InstalledProduct.CurrentUser, InstalledProduct.GroupMembers() ?? []);
            Assert.NotEmpty(Directory.EnumerateFileSystemEntries(repository));

            InstallerUnderTest.Install(msi).AssertSucceeded();
            reinstalled = true;
            status = await InstalledProduct.WaitForServiceAsync(Ct);
            Assert.True(status.ExitCode == 0, status.ToString());

            Assert.Contains(name, (await SucceedsAsync(cli, "repo", "list")).Output, StringComparison.Ordinal);
            Assert.Contains(name, (await SucceedsAsync(cli, "plan", "list")).Output, StringComparison.Ordinal);
            // The stored key came back too: the plan backs up again without a password.
            await SucceedsAsync(InstalledProduct.Cli(), "plan", "run", name);
        }
        finally
        {
            if (reinstalled || InstalledProduct.ServiceExists)
            {
                InstallerUnderTest.Uninstall(msi).AssertSucceeded();
            }
        }
    }

    private static async Task<CliResult> SucceedsAsync(InstalledCli cli, params string[] arguments)
    {
        var result = await cli.RunAsync(Ct, arguments);
        Assert.True(result.ExitCode == 0, $"shadow-backup {string.Join(' ', arguments)}: {result}");
        return result;
    }
}
