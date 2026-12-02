using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShadowBackup.Cli.Tests;

/// <summary>The whole M1 command set, end to end, as a user would run it.</summary>
public sealed partial class CliSmokeTests
{
    private static readonly string[] KeepLastOnly =
        ["--keep-last", "1", "--keep-hourly", "0", "--keep-daily", "0", "--keep-weekly", "0", "--keep-monthly", "0", "--keep-yearly", "0"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Init_backup_snapshots_ls_restore_verify_forget_prune()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "sub", "data.bin"), RandomBytes(500_000, 1), Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "old.bin"), RandomBytes(300_000, 2), Ct);
        await CreateJunctionAsync(Path.Combine(source, "archive"), temp.Path);
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("smoke-test");

        var init = await cli.RunAsync("init");
        AssertSucceeded(init);

        var first = await cli.RunAsync("backup", source, "--tag", "first");
        AssertSucceeded(first);
        File.Delete(Path.Combine(source, "old.bin"));
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha, edited", Ct);
        var second = await cli.RunAsync("backup", source);
        AssertSucceeded(second);
        var firstId = SnapshotId(first);
        var secondId = SnapshotId(second);

        var snapshots = await cli.RunAsync("snapshots");
        AssertSucceeded(snapshots);
        Assert.Contains(firstId[..8], snapshots.Output, StringComparison.Ordinal);
        Assert.Contains(secondId[..8], snapshots.Output, StringComparison.Ordinal);
        Assert.Contains("2 snapshots", snapshots.Output, StringComparison.Ordinal);

        var ls = await cli.RunAsync("ls", firstId[..8], "Documents", "--recursive");
        AssertSucceeded(ls);
        Assert.Contains(@"Documents\old.bin", ls.Output, StringComparison.Ordinal);
        Assert.Contains(@"Documents\sub\data.bin", ls.Output, StringComparison.Ordinal);
        var junction = ls.Output.Split(Environment.NewLine).Single(line => line.Contains("archive", StringComparison.Ordinal));
        Assert.StartsWith("junction", junction, StringComparison.Ordinal);
        Assert.EndsWith($@"Documents\archive -> {temp.Path}", junction, StringComparison.Ordinal);

        var restore = await cli.RunAsync("restore", firstId, "--target", temp.Combine("restored"));
        AssertSucceeded(restore);
        Assert.Equal("alpha", await File.ReadAllTextAsync(temp.Combine("restored", "Documents", "a.txt"), Ct));
        Assert.Equal(RandomBytes(300_000, 2), await File.ReadAllBytesAsync(temp.Combine("restored", "Documents", "old.bin"), Ct));

        var verify = await cli.RunAsync("verify", "--read-data");
        AssertSucceeded(verify);
        Assert.Contains("No problems found.", verify.Output, StringComparison.Ordinal);

        var forget = await cli.RunAsync(["forget", .. KeepLastOnly]);
        AssertSucceeded(forget);
        Assert.Contains("1 snapshot kept, 1 removed.", forget.Output, StringComparison.Ordinal);

        var prune = await cli.RunAsync("prune", "--waste-threshold", "0%");
        AssertSucceeded(prune);
        Assert.StartsWith("Freed ", prune.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[^1], StringComparison.Ordinal);

        // After forget and prune, only the second snapshot is left, and it is intact and complete.
        using var remaining = JsonDocument.Parse((await cli.RunAsync("snapshots", "--json")).Output);
        Assert.Equal([secondId], remaining.RootElement.EnumerateArray().Select(snapshot => snapshot.GetProperty("id").GetString()));
        AssertSucceeded(await cli.RunAsync("verify", "--read-data"));
        var final = await cli.RunAsync("restore", secondId, "--target", temp.Combine("final"));
        AssertSucceeded(final);
        Assert.Equal("alpha, edited", await File.ReadAllTextAsync(temp.Combine("final", "Documents", "a.txt"), Ct));
        Assert.Equal(RandomBytes(500_000, 1), await File.ReadAllBytesAsync(temp.Combine("final", "Documents", "sub", "data.bin"), Ct));
        Assert.False(File.Exists(temp.Combine("final", "Documents", "old.bin")));
    }

    private static void AssertSucceeded(CliResult result) =>
        Assert.True(result.ExitCode == ExitCode.Success, $"exit {result.ExitCode}{Environment.NewLine}{result.Output}{result.Error}");

    private static string SnapshotId(CliResult backup) => SnapshotIdPattern().Match(backup.Output).Groups[1].Value;

    private static async Task CreateJunctionAsync(string path, string target)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /s /c \"mklink /J \"{path}\" \"{target}\"\"")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        await process.StandardOutput.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        Assert.Equal(0, process.ExitCode);
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    [GeneratedRegex("Snapshot ([0-9a-f]{64}) saved")]
    private static partial Regex SnapshotIdPattern();
}
