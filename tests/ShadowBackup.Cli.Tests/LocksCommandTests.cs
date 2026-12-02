using ShadowBackup.Format;
using ShadowBackup.Locks;
using ShadowBackup.Storage;

namespace ShadowBackup.Cli.Tests;

public sealed class LocksCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Locks_reports_an_unlocked_repository()
    {
        using var temp = new TempDirectory();
        var cli = await InitAsync(temp);

        var result = await cli.RunAsync("locks");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Contains("No locks.", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Locks_lists_a_stale_lock_and_removes_it_on_request()
    {
        using var temp = new TempDirectory();
        var cli = await InitAsync(temp);
        var name = await PlantAsync(temp, exclusive: true, TimeSpan.FromHours(2));
        var id = name["locks/".Length..];

        var listed = await cli.RunAsync("locks");
        var removed = await cli.RunAsync("locks", "--remove", id[..8]);
        var after = await cli.RunAsync("locks");

        Assert.Equal(ExitCode.Success, listed.ExitCode);
        Assert.Contains(id[..12], listed.Output, StringComparison.Ordinal);
        Assert.Contains("OTHER-HOST", listed.Output, StringComparison.Ordinal);
        Assert.Contains("4242", listed.Output, StringComparison.Ordinal);
        Assert.Contains("prune", listed.Output, StringComparison.Ordinal);
        Assert.Contains("exclusive", listed.Output, StringComparison.Ordinal);
        Assert.Contains("stale", listed.Output, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, removed.ExitCode);
        Assert.Contains($"Removed lock {id}", removed.Output, StringComparison.Ordinal);
        Assert.Contains("No locks.", after.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_lock_that_is_not_stale_is_removed_only_with_force()
    {
        using var temp = new TempDirectory();
        var cli = await InitAsync(temp);
        var id = (await PlantAsync(temp, exclusive: true, TimeSpan.FromMinutes(1)))["locks/".Length..];

        var refused = await cli.RunAsync("locks", "--remove", id);
        var forced = await cli.RunAsync("locks", "--remove", id, "--force");

        Assert.Equal(ExitCode.Failure, refused.ExitCode);
        Assert.Contains("not stale", refused.Error, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, forced.ExitCode);
    }

    [Fact]
    public async Task Backup_fails_clearly_while_another_host_holds_an_exclusive_lock()
    {
        using var temp = new TempDirectory();
        var cli = await InitAsync(temp);
        Directory.CreateDirectory(temp.Combine("src"));
        await PlantAsync(temp, exclusive: true, TimeSpan.FromMinutes(1));

        var result = await cli.RunAsync("backup", temp.Combine("src"), "--lock-wait", "0");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("locked", result.Error, StringComparison.Ordinal);
        Assert.Contains("prune", result.Error, StringComparison.Ordinal);
    }

    private static async Task<CliRunner> InitAsync(TempDirectory temp)
    {
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        Assert.Equal(ExitCode.Success, (await cli.RunAsync("init")).ExitCode);
        return cli;
    }

    /// <summary>Writes a lock as if another machine held it, last refreshed <paramref name="age"/> ago.</summary>
    private static async Task<string> PlantAsync(TempDirectory temp, bool exclusive, TimeSpan age)
    {
        var repository = await Repository.OpenAsync(new LocalFileSystemBackend(temp.Combine("repo")), Credential.FromPassword("pw"), Ct);
        var refreshed = DateTimeOffset.UtcNow - age;
        var document = new LockDocument(exclusive, "OTHER-HOST", 4242, exclusive ? "prune" : "backup", refreshed, refreshed);
        return await new LockManager(repository.Backend, repository.Keys, repository.LockEnvironment).WriteAsync(document, Ct);
    }
}
