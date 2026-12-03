using System.CommandLine;

using ShadowBackup.Cli.Commands;

namespace ShadowBackup.Cli;

/// <summary>Builds the command tree and runs one command line. The CLI holds no engine logic.</summary>
internal static class CliApp
{
    public static async Task<int> RunAsync(string[] args, CliHost host, CancellationToken cancellationToken)
    {
        var globals = new GlobalOptions();
        var root = new RootCommand("Shadow Backup: encrypted, deduplicating backups.")
        {
            globals.Repository,
            globals.UseRecoveryKey,
            globals.Verbose,
            globals.LockWait,
            globals.Offline,
        };
        root.Subcommands.Add(InitCommand.Create(host, globals));
        root.Subcommands.Add(KeyCommand.Create(host, globals));
        root.Subcommands.Add(BackupCommand.Create(host, globals));
        root.Subcommands.Add(RestoreCommand.Create(host, globals));
        root.Subcommands.Add(VerifyCommand.Create(host, globals));
        root.Subcommands.Add(SnapshotsCommand.Create(host, globals));
        root.Subcommands.Add(LsCommand.Create(host, globals));
        root.Subcommands.Add(LocksCommand.Create(host, globals));
        root.Subcommands.Add(ForgetCommand.Create(host, globals));
        root.Subcommands.Add(PruneCommand.Create(host, globals));
        root.Subcommands.Add(ServiceCommand.Create(host, globals));
        root.Subcommands.Add(RepoCommand.Create(host, globals));
        root.Subcommands.Add(RunsCommand.Create(host, globals));
        root.Subcommands.Add(PlanCommand.Create(host, globals));

        var parseResult = root.Parse(args);
        if (parseResult.Errors.Count > 0)
        {
            foreach (var error in parseResult.Errors)
            {
                await host.Error.WriteLineAsync($"error: {error.Message}").ConfigureAwait(false);
            }

            await host.Error.WriteLineAsync("Run 'shadow-backup --help' for usage.").ConfigureAwait(false);
            return (int)ExitCode.UsageError;
        }

        var configuration = new InvocationConfiguration
        {
            Output = host.Output,
            Error = host.Error,
            EnableDefaultExceptionHandler = false,
        };
        return await parseResult.InvokeAsync(configuration, cancellationToken).ConfigureAwait(false);
    }
}
