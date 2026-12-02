using System.Text.RegularExpressions;

namespace ShadowBackup.Cli.Tests;

/// <summary>Offline <c>init</c>, <c>backup</c> and <c>restore</c> with a UNC <c>--repo</c> (SMB backend, spec #26).</summary>
public sealed partial class SmbRepositoryCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Init_backup_and_restore_work_with_a_repository_on_an_smb_share()
    {
        using var temp = new TempDirectory();
        var repo = LoopbackShare.UncPathOf(temp.Combine("repo"));
        Assert.SkipWhen(repo is null, LoopbackShare.SkipReason);
        var source = temp.Combine("source");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "sub", "b.bin"), [.. Enumerable.Range(0, 70_000).Select(i => (byte)(i * 7))], Ct);
        var cli = new CliRunner().WithPassword("pw");

        var init = await cli.RunAsync("init", "--repo", repo!);
        var backup = await cli.RunAsync("backup", "--repo", repo!, source);
        var snapshotId = SnapshotIdPattern().Match(backup.Output).Groups[1].Value;
        var restore = await cli.RunAsync("restore", "--repo", repo!, snapshotId, "--target", temp.Combine("restored"));

        Assert.Equal(ExitCode.Success, init.ExitCode);
        Assert.Contains(repo!, init.Output, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, backup.ExitCode);
        Assert.Equal(ExitCode.Success, restore.ExitCode);
        Assert.True(Directory.Exists(temp.Combine("repo", "snapshots")), "the repository is on the share's folder");
        Assert.Equal("alpha", await File.ReadAllTextAsync(temp.Combine("restored", "source", "a.txt"), Ct));
        Assert.Equal(70_000, new FileInfo(temp.Combine("restored", "source", "sub", "b.bin")).Length);
    }

    [Fact]
    public async Task An_unreachable_share_fails_with_a_clear_message_naming_the_share()
    {
        var result = await new CliRunner().WithPassword("pw").RunAsync("snapshots", "--repo", @"\\localhost\sb-no-such-share-7f3a\repo");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains(@"error: The share \\localhost\sb-no-such-share-7f3a cannot be reached", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Unexpected", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Init_on_an_unreachable_share_fails_with_the_same_clear_message()
    {
        var result = await new CliRunner().WithPassword("pw").RunAsync("init", "--repo", @"\\localhost\sb-no-such-share-7f3a\repo");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("cannot be reached", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Unexpected", result.Error, StringComparison.Ordinal);
    }

    [GeneratedRegex("Snapshot ([0-9a-f]{64}) saved")]
    private static partial Regex SnapshotIdPattern();
}
