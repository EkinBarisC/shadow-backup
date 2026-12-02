using System.Text.RegularExpressions;

namespace ShadowBackup.Cli.Tests;

public sealed partial class VerifyCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Verify_of_an_intact_repository_succeeds_structurally_with_all_data_and_with_a_subset()
    {
        using var temp = new TempDirectory();
        var (cli, _) = await RepositoryWithOneSnapshotAsync(temp);

        var structural = await cli.RunAsync("verify");
        var data = await cli.RunAsync("verify", "--read-data");
        var subset = await cli.RunAsync("verify", "--read-data-subset", "50%");

        Assert.Equal(ExitCode.Success, structural.ExitCode);
        Assert.Contains("No problems found", structural.Output, StringComparison.Ordinal);
        Assert.Contains("1 snapshot", structural.Output, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, data.ExitCode);
        Assert.Equal(ExitCode.Success, subset.ExitCode);
    }

    [Fact]
    public async Task A_tampered_pack_fails_verify_naming_the_pack_the_snapshot_and_the_file()
    {
        using var temp = new TempDirectory();
        var (cli, snapshotId) = await RepositoryWithOneSnapshotAsync(temp);
        var pack = Directory.GetFiles(temp.Combine("repo", "data"), "*", SearchOption.AllDirectories).MaxBy(file => new FileInfo(file).Length)!;
        var bytes = await File.ReadAllBytesAsync(pack, Ct);
        bytes[bytes.Length / 2] ^= 0x01; // inside big.bin's data, not the small security descriptor blob before it
        await File.WriteAllBytesAsync(pack, bytes, Ct);

        var result = await cli.RunAsync("verify");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains(Path.GetFileName(pack), result.Output, StringComparison.Ordinal);
        Assert.Contains(snapshotId, result.Output, StringComparison.Ordinal);
        Assert.Contains(Path.Join("Documents", "big.bin"), result.Output, StringComparison.Ordinal);
        Assert.Contains("1 problem", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0%")]
    [InlineData("101%")]
    [InlineData("half")]
    public async Task An_invalid_subset_is_a_usage_error(string subset)
    {
        using var temp = new TempDirectory();
        var (cli, _) = await RepositoryWithOneSnapshotAsync(temp);

        var result = await cli.RunAsync("verify", "--read-data-subset", subset);

        Assert.Equal(ExitCode.UsageError, result.ExitCode);
    }

    private static async Task<(CliRunner Cli, string SnapshotId)> RepositoryWithOneSnapshotAsync(TempDirectory temp)
    {
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(Path.Combine(source, "big.bin"), RandomBytes(200_000), Ct);
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        await cli.RunAsync("init");
        var backup = await cli.RunAsync("backup", source);
        return (cli, SnapshotIdPattern().Match(backup.Output).Groups[1].Value);
    }

    private static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        new Random(18).NextBytes(bytes);
        return bytes;
    }

    [GeneratedRegex("Snapshot ([0-9a-f]{64}) saved")]
    private static partial Regex SnapshotIdPattern();
}
