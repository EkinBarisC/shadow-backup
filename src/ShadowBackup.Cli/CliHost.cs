namespace ShadowBackup.Cli;

/// <summary>Everything the CLI touches outside the process: output streams, environment and the password prompt.</summary>
internal sealed class CliHost(TextWriter output, TextWriter error, Func<string, string?> getEnvironmentVariable, IPasswordPrompt passwordPrompt)
{
    /// <summary>Normal command output (results, tables, JSON).</summary>
    public TextWriter Output { get; } = output;

    /// <summary>Errors, prompts and, with <c>--verbose</c>, structured logs.</summary>
    public TextWriter Error { get; } = error;

    public IPasswordPrompt PasswordPrompt { get; } = passwordPrompt;

    /// <summary>Where live progress is drawn (a terminal), or <see langword="null"/> when nobody watches (redirected, scripts, tests).</summary>
    public TextWriter? Progress { get; init; }

    public string? GetEnvironmentVariable(string name) => getEnvironmentVariable(name);

    public static CliHost FromConsole() =>
        new(Console.Out, Console.Error, Environment.GetEnvironmentVariable, new ConsolePasswordPrompt())
        {
            Progress = Console.IsErrorRedirected ? null : Console.Error,
        };
}

/// <summary>Environment variables the CLI reads.</summary>
internal static class CliEnvironment
{
    public const string RepositoryVariable = "SHADOW_BACKUP_REPOSITORY";
    public const string PasswordVariable = "SHADOW_BACKUP_PASSWORD";

    /// <summary>The recovery key, read only when <c>--recovery-key</c> is given.</summary>
    public const string RecoveryKeyVariable = "SHADOW_BACKUP_RECOVERY_KEY";

    /// <summary>The new password for <c>key passwd</c>.</summary>
    public const string NewPasswordVariable = "SHADOW_BACKUP_NEW_PASSWORD";
}
