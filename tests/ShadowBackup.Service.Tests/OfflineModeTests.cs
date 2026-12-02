using System.Text.Json;
using System.Text.RegularExpressions;

using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// How the CLI picks between the service and Offline mode: <c>--offline</c> works on a repository folder in-process
/// without any service; without it, a folder given as <c>--repo</c> is attached to the service implicitly.
/// </summary>
public sealed partial class OfflineModeTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Offline_init_snapshots_ls_restore_and_verify_work_without_a_service_and_snapshots_have_no_owner()
    {
        var path = _temp.Combine("repo");
        var source = _temp.Combine("Documents");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);

        // A pipe nobody serves, with the service reported not installed: any attempt to use it would fail.
        var cli = new CliRunner()
            .WithEnvironment(CliEnvironment.PipeVariable, $"ShadowBackup.Tests.{Guid.NewGuid():N}")
            .WithEnvironment(CliEnvironment.RepositoryVariable, path)
            .WithPassword(Password);

        var init = await cli.RunAsync("init");
        var backup = await cli.RunAsync("backup", source);
        var snapshotId = SnapshotSaved().Match(backup.Output).Groups[1].Value;
        var snapshots = await cli.RunAsync("snapshots", "--json");
        var ls = await cli.RunAsync("ls", snapshotId, "--recursive");
        var restore = await cli.RunAsync("restore", snapshotId, "--target", _temp.Combine("restored"));
        var verify = await cli.RunAsync("verify", "--read-data");

        Assert.Equal(ExitCode.Success, init.ExitCode);
        Assert.Equal(ExitCode.Success, backup.ExitCode);
        Assert.Equal(ExitCode.Success, snapshots.ExitCode);
        Assert.Equal(snapshotId, JsonDocument.Parse(snapshots.Output).RootElement[0].GetProperty("id").GetString());
        Assert.Equal(ExitCode.Success, ls.ExitCode);
        Assert.Contains("a.txt", ls.Output, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, restore.ExitCode);
        Assert.Equal("alpha", await File.ReadAllTextAsync(Path.Combine(_temp.Combine("restored"), "Documents", "a.txt"), Ct));
        Assert.Equal(ExitCode.Success, verify.ExitCode);

        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        Assert.Null(Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct)).OwnerSid);
    }

    [Theory]
    [InlineData("repo", "list")]
    [InlineData("runs")]
    [InlineData("service", "status")]
    public async Task A_command_that_needs_the_service_is_a_usage_error_offline(params string[] command)
    {
        var result = await new CliRunner().RunAsync(command);

        Assert.Equal(ExitCode.UsageError, result.ExitCode);
        Assert.Contains("no offline mode", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_offline_a_folder_is_attached_to_the_service_once_and_then_used_without_its_password()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = _temp.Combine("laptop");
        var source = _temp.Combine("Documents");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        using (await TestRepository.InitAsync(new LocalFileSystemBackend(path), Password, Ct))
        {
        }

        var first = await service.Cli().WithPassword(Password).RunAsync("verify", "--repo", path);
        var second = await service.Cli().RunAsync("backup", source, "--repo", path);
        var list = await service.Cli().RunAsync("repo", "list", "--json");

        Assert.Equal(ExitCode.Success, first.ExitCode);
        Assert.Contains($"Registered {path} with the service as laptop", first.Error, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, second.ExitCode);
        Assert.Equal(string.Empty, second.Error);
        var registered = Assert.Single(JsonDocument.Parse(list.Output).RootElement.EnumerateArray());
        Assert.Equal(path, registered.GetProperty("path").GetString());

        // The service made the backup: the snapshot records the caller as its owner.
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        Assert.NotNull(Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct)).OwnerSid);
    }

    [Fact]
    public async Task Without_offline_init_creates_the_repository_through_the_service_with_the_M1_output()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = _temp.Combine("home");

        var result = await service.Cli().WithPassword(Password).RunAsync("init", "--repo", path);

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Matches($"^Created repository [0-9a-f-]{{36}} at {Regex.Escape(path)}\r?\n", result.Output);
        Assert.Contains("Recovery key (shown only once", result.Output, StringComparison.Ordinal);
        Assert.Contains("Registered it with the service as home", result.Error, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("verify", "--repo", "home")).ExitCode);
    }

    [Fact]
    public async Task Without_offline_init_needs_a_folder_not_a_name()
    {
        await using var service = await ServiceTestHost.StartAsync();

        var result = await service.Cli().WithPassword(Password).RunAsync("init", "--repo", "home");

        Assert.Equal(ExitCode.UsageError, result.ExitCode);
    }

    [GeneratedRegex("Snapshot ([0-9a-f]{64}) saved")]
    private static partial Regex SnapshotSaved();
}
