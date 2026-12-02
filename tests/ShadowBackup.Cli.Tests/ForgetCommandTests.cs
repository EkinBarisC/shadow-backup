using System.Text.Json;

namespace ShadowBackup.Cli.Tests;

public sealed class ForgetCommandTests
{
    private static readonly string[] KeepLastOnly =
        ["--keep-last", "1", "--keep-hourly", "0", "--keep-daily", "0", "--keep-weekly", "0", "--keep-monthly", "0", "--keep-yearly", "0"];

    [Fact]
    public async Task A_dry_run_shows_what_would_be_kept_and_removed_then_forget_removes_it()
    {
        using var temp = new TempDirectory();
        var (cli, ids) = await RepositoryWithSnapshotsAsync(temp, 3);

        var dryRun = await cli.RunAsync(["forget", .. KeepLastOnly, "--dry-run"]);
        var afterDryRun = await cli.RunAsync("snapshots", "--json");
        var forget = await cli.RunAsync(["forget", .. KeepLastOnly]);
        var after = await cli.RunAsync("snapshots", "--json");

        Assert.Equal(ExitCode.Success, dryRun.ExitCode);
        var lines = dryRun.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(lines, line => line.StartsWith("remove ", StringComparison.Ordinal) && line.Contains(ids[0][..8], StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith("keep ", StringComparison.Ordinal) && line.Contains(ids[2][..8], StringComparison.Ordinal) && line.Contains("last", StringComparison.Ordinal));
        Assert.Equal("Dry run: 1 snapshot would be kept, 2 removed.", lines[^1]);
        Assert.Equal(3, Count(afterDryRun.Output));
        Assert.Equal(ExitCode.Success, forget.ExitCode);
        Assert.EndsWith("1 snapshot kept, 2 removed." + Environment.NewLine, forget.Output, StringComparison.Ordinal);
        Assert.Equal(1, Count(after.Output));
    }

    [Fact]
    public async Task Forget_json_lists_each_group_with_its_decisions()
    {
        using var temp = new TempDirectory();
        var (cli, ids) = await RepositoryWithSnapshotsAsync(temp, 2);

        var result = await cli.RunAsync(["forget", .. KeepLastOnly, "--dry-run", "--json"]);

        Assert.Equal(ExitCode.Success, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        Assert.True(json.RootElement.GetProperty("dryRun").GetBoolean());
        var group = Assert.Single(json.RootElement.GetProperty("groups").EnumerateArray().ToList());
        Assert.Equal(JsonValueKind.Null, group.GetProperty("plan").ValueKind);
        Assert.Equal(Environment.MachineName, group.GetProperty("host").GetString());
        var snapshots = group.GetProperty("snapshots").EnumerateArray().ToList();
        Assert.Equal(ids, snapshots.Select(s => s.GetProperty("id").GetString()));
        Assert.Equal([false, true], snapshots.Select(s => s.GetProperty("keep").GetBoolean()));
        Assert.Equal(["last"], snapshots[1].GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));
    }

    [Fact]
    public async Task A_policy_that_keeps_nothing_is_a_usage_error()
    {
        using var temp = new TempDirectory();
        var (cli, _) = await RepositoryWithSnapshotsAsync(temp, 1);

        var result = await cli.RunAsync(["forget", "--keep-last", "0", .. KeepLastOnly[2..]]);
        var negative = await cli.RunAsync("forget", "--keep-daily", "-1");

        Assert.Equal(ExitCode.UsageError, result.ExitCode);
        Assert.Contains("keep at least one", result.Error, StringComparison.Ordinal);
        Assert.Equal(ExitCode.UsageError, negative.ExitCode);
    }

    [Fact]
    public async Task Unlimited_is_accepted_for_any_count()
    {
        using var temp = new TempDirectory();
        var (cli, _) = await RepositoryWithSnapshotsAsync(temp, 2);

        var result = await cli.RunAsync("forget", "--keep-last", "unlimited", "--dry-run");

        Assert.True(result.ExitCode == ExitCode.Success, result.Error);
        Assert.Contains("2 snapshots would be kept, 0 removed.", result.Output, StringComparison.Ordinal);
    }

    private static async Task<(CliRunner Cli, string[] Ids)> RepositoryWithSnapshotsAsync(TempDirectory temp, int count)
    {
        var source = temp.Combine("src");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", TestContext.Current.CancellationToken);
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        Assert.Equal(ExitCode.Success, (await cli.RunAsync("init")).ExitCode);
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(ExitCode.Success, (await cli.RunAsync("backup", source)).ExitCode);
        }

        using var json = JsonDocument.Parse((await cli.RunAsync("snapshots", "--json")).Output);
        return (cli, [.. json.RootElement.EnumerateArray().Select(s => s.GetProperty("id").GetString()!)]);
    }

    private static int Count(string snapshotsJson)
    {
        using var json = JsonDocument.Parse(snapshotsJson);
        return json.RootElement.GetArrayLength();
    }
}
