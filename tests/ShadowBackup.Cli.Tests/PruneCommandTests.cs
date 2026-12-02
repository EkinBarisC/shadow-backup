namespace ShadowBackup.Cli.Tests;

public sealed class PruneCommandTests
{
    private static readonly string[] KeepLastOnly =
        ["--keep-last", "1", "--keep-hourly", "0", "--keep-daily", "0", "--keep-weekly", "0", "--keep-monthly", "0", "--keep-yearly", "0"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Forget_then_prune_reports_and_frees_space_and_the_kept_snapshot_still_verifies_and_restores()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("src");
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(Path.Combine(source, "keep.bin"), RandomBytes(300_000, 1), Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "gone.bin"), RandomBytes(300_000, 2), Ct);
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        Assert.Equal(ExitCode.Success, (await cli.RunAsync("init")).ExitCode);
        Assert.Equal(ExitCode.Success, (await cli.RunAsync("backup", source)).ExitCode);
        File.Delete(Path.Combine(source, "gone.bin"));
        Assert.Equal(ExitCode.Success, (await cli.RunAsync("backup", source)).ExitCode);
        Assert.Equal(ExitCode.Success, (await cli.RunAsync(["forget", .. KeepLastOnly])).ExitCode);

        var dryRun = await cli.RunAsync("prune", "--dry-run");
        var prune = await cli.RunAsync("prune", "--waste-threshold", "0%");
        var again = await cli.RunAsync("prune");
        var verify = await cli.RunAsync("verify", "--read-data");
        using var snapshots = System.Text.Json.JsonDocument.Parse((await cli.RunAsync("snapshots", "--json")).Output);
        var kept = snapshots.RootElement.EnumerateArray().Single().GetProperty("id").GetString()!;
        var restore = await cli.RunAsync("restore", kept, "-t", temp.Combine("out"));

        Assert.True(dryRun.ExitCode == ExitCode.Success, dryRun.Error);
        Assert.StartsWith("Dry run: would free ", LastLine(dryRun.Output), StringComparison.Ordinal);
        Assert.True(prune.ExitCode == ExitCode.Success, prune.Error);
        Assert.StartsWith("Freed ", LastLine(prune.Output), StringComparison.Ordinal);
        Assert.Contains("unused", prune.Output, StringComparison.Ordinal);
        Assert.Equal("Freed 0 B, rewrote 0 B.", LastLine(again.Output));
        Assert.True(verify.ExitCode == ExitCode.Success, verify.Output + verify.Error);
        Assert.True(restore.ExitCode == ExitCode.Success, restore.Error);
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(source, "keep.bin"), Ct), await File.ReadAllBytesAsync(Path.Combine(temp.Combine("out"), "src", "keep.bin"), Ct));
    }

    [Theory]
    [InlineData("101%")]
    [InlineData("-1")]
    [InlineData("lots")]
    public async Task An_invalid_waste_threshold_is_a_usage_error(string threshold)
    {
        using var temp = new TempDirectory();
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");

        var result = await cli.RunAsync("prune", "--waste-threshold", threshold);

        Assert.Equal(ExitCode.UsageError, result.ExitCode);
        Assert.Contains("--waste-threshold", result.Error, StringComparison.Ordinal);
    }

    private static string LastLine(string output) => output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[^1];

    private static byte[] RandomBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
