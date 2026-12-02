using System.Text.Json;

namespace ShadowBackup.Cli.Tests;

public sealed class CliConventionTests
{
    [Fact]
    public async Task An_unknown_option_is_a_usage_error()
    {
        var result = await new CliRunner().RunAsync("init", "--no-such-option");

        Assert.Equal(ExitCode.UsageError, result.ExitCode);
        Assert.Contains("--no-such-option", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_repository_location_is_a_usage_error()
    {
        var result = await new CliRunner().WithPassword("pw").RunAsync("init");

        Assert.Equal(ExitCode.UsageError, result.ExitCode);
        Assert.Contains(CliEnvironment.RepositoryVariable, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_succeeds_and_lists_the_commands()
    {
        var result = await new CliRunner().RunAsync("--help");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Contains("init", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verbose_writes_structured_json_logs_including_the_failure_details()
    {
        using var temp = new TempDirectory();
        await File.WriteAllTextAsync(temp.Combine("notes.txt"), "mine", TestContext.Current.CancellationToken);

        var result = await new CliRunner().WithPassword("pw").RunAsync("init", "-r", temp.Path, "--verbose");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        var logLines = result.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith('{'))
            .Select(line => JsonDocument.Parse(line).RootElement)
            .ToList();
        Assert.NotEmpty(logLines);
        Assert.All(logLines, line => Assert.True(line.TryGetProperty("level", out _)));
        Assert.Contains(logLines, line => line.GetProperty("level").GetString() == "Error"
            && line.GetProperty("exception").GetString()!.Contains("   at ", StringComparison.Ordinal));
    }
}
