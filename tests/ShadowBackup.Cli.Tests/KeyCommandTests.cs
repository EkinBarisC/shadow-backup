using System.Text.RegularExpressions;

using ShadowBackup.Storage;

namespace ShadowBackup.Cli.Tests;

public sealed partial class KeyCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Init_shows_a_recovery_key_that_opens_the_repository()
    {
        using var temp = new TempDirectory();

        var result = await new CliRunner().WithPassword("pw").RunAsync("init", "-r", temp.Path);

        Assert.Equal(ExitCode.Success, result.ExitCode);
        var shown = Assert.Single(RecoveryKeyPattern().Matches(result.Output)).Value;
        await Repository.OpenAsync(new LocalFileSystemBackend(temp.Path), Credential.FromRecoveryKey(shown), Ct);
    }

    [Fact]
    public async Task Key_passwd_replaces_the_password()
    {
        using var temp = new TempDirectory();
        await new CliRunner().WithPassword("old").RunAsync("init", "-r", temp.Path);

        var result = await new CliRunner()
            .WithPassword("old")
            .WithEnvironment(CliEnvironment.NewPasswordVariable, "new")
            .RunAsync("key", "passwd", "-r", temp.Path);

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Contains("Password changed", result.Output, StringComparison.Ordinal);
        await Repository.OpenAsync(new LocalFileSystemBackend(temp.Path), Credential.FromPassword("new"), Ct);
        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => Repository.OpenAsync(new LocalFileSystemBackend(temp.Path), Credential.FromPassword("old"), Ct));
        Assert.Equal(RepositoryError.WrongCredential, error.Error);
    }

    [Fact]
    public async Task Key_passwd_prompts_for_the_current_password_then_the_new_one_twice()
    {
        using var temp = new TempDirectory();
        await new CliRunner().WithPassword("old").RunAsync("init", "-r", temp.Path);
        var cli = new CliRunner().WithTypedPasswords("old", "new", "new");

        var result = await cli.RunAsync("key", "passwd", "-r", temp.Path);

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Equal(3, cli.Prompts.Count);
        await Repository.OpenAsync(new LocalFileSystemBackend(temp.Path), Credential.FromPassword("new"), Ct);
    }

    [Fact]
    public async Task A_forgotten_password_is_reset_with_the_recovery_key()
    {
        using var temp = new TempDirectory();
        var init = await new CliRunner().WithPassword("forgotten").RunAsync("init", "-r", temp.Path);
        var recoveryKey = RecoveryKeyPattern().Match(init.Output).Value;

        var result = await new CliRunner()
            .WithEnvironment(CliEnvironment.RecoveryKeyVariable, recoveryKey)
            .WithEnvironment(CliEnvironment.NewPasswordVariable, "fresh")
            .RunAsync("key", "passwd", "--recovery-key", "-r", temp.Path);

        Assert.Equal(ExitCode.Success, result.ExitCode);
        await Repository.OpenAsync(new LocalFileSystemBackend(temp.Path), Credential.FromPassword("fresh"), Ct);
    }

    [Fact]
    public async Task A_mistyped_recovery_key_is_reported_as_a_typo()
    {
        using var temp = new TempDirectory();
        var init = await new CliRunner().WithPassword("pw").RunAsync("init", "-r", temp.Path);
        var recoveryKey = RecoveryKeyPattern().Match(init.Output).Value;
        var mistyped = (recoveryKey[0] == 'A' ? "B" : "A") + recoveryKey[1..];
        var cli = new CliRunner().WithTypedPasswords(mistyped);

        var result = await cli.RunAsync("key", "recovery", "--recovery-key", "-r", temp.Path);

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("mistyped", result.Error, StringComparison.Ordinal);
        Assert.Equal(["Recovery key: "], cli.Prompts);
    }

    [Fact]
    public async Task Key_recovery_shows_a_new_recovery_key_and_invalidates_the_old_one()
    {
        using var temp = new TempDirectory();
        var init = await new CliRunner().WithPassword("pw").RunAsync("init", "-r", temp.Path);
        var oldKey = RecoveryKeyPattern().Match(init.Output).Value;

        var result = await new CliRunner().WithPassword("pw").RunAsync("key", "recovery", "-r", temp.Path);

        Assert.Equal(ExitCode.Success, result.ExitCode);
        var newKey = Assert.Single(RecoveryKeyPattern().Matches(result.Output)).Value;
        Assert.NotEqual(oldKey, newKey);
        await Repository.OpenAsync(new LocalFileSystemBackend(temp.Path), Credential.FromRecoveryKey(newKey), Ct);
        var opened = await new CliRunner()
            .WithEnvironment(CliEnvironment.RecoveryKeyVariable, oldKey)
            .WithEnvironment(CliEnvironment.NewPasswordVariable, "x")
            .RunAsync("key", "passwd", "--recovery-key", "-r", temp.Path);
        Assert.Equal(ExitCode.Failure, opened.ExitCode);
        Assert.Contains("Wrong recovery key", opened.Error, StringComparison.Ordinal);
    }

    [GeneratedRegex("[A-Z2-7]{7}(-[A-Z2-7]{7}){7}")]
    private static partial Regex RecoveryKeyPattern();
}
