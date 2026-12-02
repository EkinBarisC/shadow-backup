namespace ShadowBackup.Cli.Tests;

public sealed class BackupProgressCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_unchanged_backup_reads_nothing_unless_force_reread_is_given()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        await cli.RunAsync("init");
        await cli.RunAsync("backup", source);

        var unchanged = await cli.RunAsync("backup", source);
        var forced = await cli.RunAsync("backup", source, "--force-reread");

        Assert.Equal(ExitCode.Success, unchanged.ExitCode);
        Assert.Contains("Read: 0 B", unchanged.Output, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, forced.ExitCode);
        Assert.Contains("Read: 5 B", forced.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Progress_goes_to_the_progress_writer_and_never_to_the_output()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw").WithProgress();
        await cli.RunAsync("init");

        var backup = await cli.RunAsync("backup", source);

        Assert.Equal(ExitCode.Success, backup.ExitCode);
        Assert.Contains("1 files", cli.ProgressText, StringComparison.Ordinal);
        Assert.DoesNotContain("1 files", backup.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("1 files", backup.Error, StringComparison.Ordinal);
    }
}
