using System.Text.Json;

using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary><c>repo add</c>, <c>repo list</c>, <c>repo remove</c> and <c>repo forget-key</c>: the CLI-to-service path.</summary>
public sealed class RepoCommandTests
{
    private const string Password = "correct horse battery staple";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Repo_add_init_creates_a_repository_through_the_service_and_shows_its_recovery_key_once()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");

        var result = await service.Cli().WithPassword(Password).RunAsync("repo", "add", path, "--name", "laptop", "--init");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Contains("Created repository", result.Output, StringComparison.Ordinal);
        Assert.Contains("Registered it as laptop", result.Output, StringComparison.Ordinal);
        Assert.Contains("Recovery key (shown only once", result.Output, StringComparison.Ordinal);
        using var opened = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
    }

    [Fact]
    public async Task Repo_add_attaches_an_existing_repository_with_its_recovery_key()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        string recoveryKey;
        using (var created = await Repository.InitAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct))
        {
            recoveryKey = created.InitialRecoveryKey!.ToDisplayString();
        }

        var result = await service.Cli().WithEnvironment(CliEnvironment.RecoveryKeyVariable, recoveryKey).RunAsync("repo", "add", path, "--recovery-key");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Contains("Registered it as repo", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Recovery key (shown only once", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repo_add_with_a_wrong_password_fails_with_the_services_message()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        using (await Repository.InitAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct))
        {
        }

        var result = await service.Cli().WithPassword("wrong").RunAsync("repo", "add", path);

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("error: Wrong password.", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repo_list_shows_registered_repositories_as_a_table_and_as_json()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        await service.Cli().WithPassword(Password).RunAsync("repo", "add", path, "--name", "laptop", "--init");

        var table = await service.Cli().RunAsync("repo", "list");
        var json = await service.Cli().RunAsync("repo", "list", "--json");

        Assert.Equal(ExitCode.Success, table.ExitCode);
        Assert.Contains("laptop", table.Output, StringComparison.Ordinal);
        Assert.Contains("stored", table.Output, StringComparison.Ordinal);
        Assert.Contains("1 repository", table.Output, StringComparison.Ordinal);
        var listed = Assert.Single(JsonDocument.Parse(json.Output).RootElement.EnumerateArray());
        Assert.Equal("laptop", listed.GetProperty("name").GetString());
        Assert.Equal(path, listed.GetProperty("path").GetString());
        Assert.Equal("local", listed.GetProperty("destination").GetString());
        Assert.True(listed.GetProperty("keyStored").GetBoolean());
    }

    [Fact]
    public async Task Repo_forget_key_revokes_the_stored_key()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        await service.Cli().WithPassword(Password).RunAsync("repo", "add", destination.Combine("repo"), "--name", "laptop", "--init");

        var result = await service.Cli().RunAsync("repo", "forget-key", "laptop");
        var json = await service.Cli().RunAsync("repo", "list", "--json");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Contains("no longer holds the key of repository laptop", result.Output, StringComparison.Ordinal);
        Assert.False(Assert.Single(JsonDocument.Parse(json.Output).RootElement.EnumerateArray()).GetProperty("keyStored").GetBoolean());
    }

    [Fact]
    public async Task Repo_remove_is_refused_for_a_standard_user_with_a_clear_permission_error()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        await service.Cli().WithPassword(Password).RunAsync("repo", "add", destination.Combine("repo"), "--name", "laptop", "--init");

        var result = await service.Cli().RunAsync("repo", "remove", "laptop");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("error: Permission denied: Removing a repository requires an administrator", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repo_remove_by_an_administrator_unregisters_the_repository_and_keeps_its_data()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        await service.Cli().WithPassword(Password).RunAsync("repo", "add", path, "--name", "laptop", "--init");

        var result = await service.Cli().RunAsync("repo", "remove", "laptop");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Contains($"Its data at {path} was not touched", result.Output, StringComparison.Ordinal);
        Assert.Contains("0 repositories", (await service.Cli().RunAsync("repo", "list")).Output, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(path, "shadow-backup.repo")));
    }

    [Fact]
    public async Task Repo_commands_naming_an_unknown_repository_say_so()
    {
        await using var service = await ServiceTestHost.StartAsync();

        var result = await service.Cli().RunAsync("repo", "forget-key", "nowhere");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("No repository named 'nowhere'", result.Error, StringComparison.Ordinal);
    }
}
