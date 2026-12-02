using System.CommandLine;

namespace ShadowBackup.Cli;

/// <summary>Options every command accepts.</summary>
internal sealed class GlobalOptions
{
    public Option<string?> Repository { get; } = new("--repo", "-r")
    {
        Description = $"Repository folder. Defaults to the {CliEnvironment.RepositoryVariable} environment variable.",
        Recursive = true,
    };

    public Option<bool> UseRecoveryKey { get; } = new("--recovery-key")
    {
        Description = $"Unlock the repository with its recovery key instead of the password (from {CliEnvironment.RecoveryKeyVariable}, else prompted).",
        Recursive = true,
    };

    public Option<bool> Verbose { get; } = new("--verbose", "-v")
    {
        Description = "Write structured (JSON) logs, including error details, to standard error.",
        Recursive = true,
    };
}
