using ShadowBackup.Storage;

namespace ShadowBackup.Cli.Tests;

public sealed class InitCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Init_creates_a_repository_that_opens_with_the_password_from_the_environment()
    {
        using var temp = new TempDirectory();
        var repo = temp.Combine("repo");

        var result = await new CliRunner().WithPassword("s3cret!").RunAsync("init", "--repo", repo);

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Contains("Created repository", result.Output, StringComparison.Ordinal);
        var opened = await Repository.OpenAsync(new LocalFileSystemBackend(repo), Credential.FromPassword("s3cret!"), Ct);
        Assert.Contains(opened.Id.ToString(), result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Init_refuses_an_existing_repository_with_a_clear_message_and_no_stack_trace()
    {
        using var temp = new TempDirectory();
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Path).WithPassword("pw");
        Assert.Equal(ExitCode.Success, (await cli.RunAsync("init")).ExitCode);

        var result = await cli.RunAsync("init");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("already holds a repository", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Init_refuses_a_folder_with_unrelated_files_and_leaves_it_untouched()
    {
        using var temp = new TempDirectory();
        await File.WriteAllTextAsync(temp.Combine("notes.txt"), "mine", Ct);

        var result = await new CliRunner().WithPassword("pw").RunAsync("init", "-r", temp.Path);

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("not empty", result.Error, StringComparison.Ordinal);
        Assert.Equal([temp.Combine("notes.txt")], Directory.GetFileSystemEntries(temp.Path));
    }

    [Fact]
    public async Task Init_prompts_twice_for_a_new_password_when_none_is_in_the_environment()
    {
        using var temp = new TempDirectory();
        var cli = new CliRunner().WithTypedPasswords("typed pw", "typed pw");

        var result = await cli.RunAsync("init", "-r", temp.Path);

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Equal(2, cli.Prompts.Count);
        await Repository.OpenAsync(new LocalFileSystemBackend(temp.Path), Credential.FromPassword("typed pw"), Ct);
    }

    [Fact]
    public async Task Init_fails_when_the_confirmation_does_not_match()
    {
        using var temp = new TempDirectory();

        var result = await new CliRunner().WithTypedPasswords("one", "two").RunAsync("init", "-r", temp.Path);

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("do not match", result.Error, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
    }

    [Fact]
    public async Task Init_without_a_password_source_is_a_usage_error()
    {
        using var temp = new TempDirectory();

        var result = await new CliRunner().RunAsync("init", "-r", temp.Path);

        Assert.Equal(ExitCode.UsageError, result.ExitCode);
        Assert.Contains(CliEnvironment.PasswordVariable, result.Error, StringComparison.Ordinal);
    }
}
