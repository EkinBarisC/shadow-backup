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

    public Option<bool> Offline { get; } = new("--offline")
    {
        Description = "Work on the repository folder in this process, without the Shadow Backup service (for recovery on a PC without it). "
            + "--repo is always a folder then; snapshots made offline have no owner.",
        Recursive = true,
    };

    public Option<int> LockWait { get; } = new("--lock-wait")
    {
        Description = "Seconds to wait for a conflicting lock (e.g. a running prune) to be released before giving up. Default: 0, fail at once.",
        HelpName = "seconds",
        Recursive = true,
    };

    public Option<bool> Verbose { get; } = new("--verbose", "-v")
    {
        Description = "Write structured (JSON) logs, including error details, to standard error.",
        Recursive = true,
    };
}
