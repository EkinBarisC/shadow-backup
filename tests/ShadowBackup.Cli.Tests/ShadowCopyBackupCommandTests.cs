using System.Text.Json;

namespace ShadowBackup.Cli.Tests;

/// <summary>
/// The offline <c>backup</c> command reads its sources from a VSS shadow copy when it can, and otherwise reads live
/// files and completes with a warning naming the cause. Each test runs in the role it describes and skips in the other.
/// </summary>
public sealed class ShadowCopyBackupCommandTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private async Task<CliRunner> CliWithRepositoryAsync()
    {
        var cli = new CliRunner()
            .WithShadowCopies(_temp.Combine("vss-state"))
            .WithEnvironment(CliEnvironment.RepositoryVariable, _temp.Combine("repo"))
            .WithPassword("pw");
        Assert.Equal(ExitCode.Success, (await cli.RunAsync("init")).ExitCode);
        return cli;
    }

    private string Documents()
    {
        var source = _temp.Combine("Documents");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        return source;
    }

    private static JsonElement OnlySnapshot(CliResult listed)
    {
        using var json = JsonDocument.Parse(listed.Output);
        return Assert.Single(json.RootElement.EnumerateArray().ToList()).Clone();
    }

    [Fact]
    public async Task Not_elevated_backup_reads_live_files_and_completes_with_a_warning_naming_the_cause()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        var source = Documents();
        var cli = await CliWithRepositoryAsync();

        var backup = await cli.RunAsync("backup", source);
        var listed = await cli.RunAsync("snapshots", "--json");

        Assert.Equal(ExitCode.CompletedWithWarnings, backup.ExitCode);
        Assert.Contains("warning: Read the live files, not a shadow copy", backup.Error, StringComparison.Ordinal);
        Assert.Contains("elevated", backup.Error, StringComparison.Ordinal);
        Assert.Contains("Snapshot ", backup.Output, StringComparison.Ordinal);
        Assert.False(OnlySnapshot(listed).GetProperty("shadowCopy").GetBoolean());
    }

    [Fact]
    public async Task Elevated_backup_reads_a_file_held_open_exclusively_from_a_shadow_copy()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var source = Documents();
        var locked = Path.Combine(source, "locked.db");
        File.WriteAllText(locked, "held open with no sharing");
        var cli = await CliWithRepositoryAsync();
        CliResult backup;
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            backup = await cli.RunAsync("backup", source);
        }

        var listed = await cli.RunAsync("snapshots", "--json");
        var snapshot = OnlySnapshot(listed);
        var restore = await cli.RunAsync("restore", snapshot.GetProperty("id").GetString()!, "--target", _temp.Combine("restored"));

        Assert.Equal(ExitCode.Success, backup.ExitCode);
        Assert.DoesNotContain("warning", backup.Error, StringComparison.Ordinal);
        Assert.True(snapshot.GetProperty("shadowCopy").GetBoolean());
        Assert.Equal(source, Assert.Single(snapshot.GetProperty("paths").EnumerateArray().ToList()).GetString());
        Assert.Equal(ExitCode.Success, restore.ExitCode);
        Assert.Equal("held open with no sharing", await File.ReadAllTextAsync(_temp.Combine("restored", "Documents", "locked.db"), Ct));
    }
}
