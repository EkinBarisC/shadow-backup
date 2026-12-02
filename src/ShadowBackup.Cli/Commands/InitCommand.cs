using System.CommandLine;

using Microsoft.Extensions.Logging;

using ShadowBackup.Storage;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>init</c>: create a new encrypted repository in an empty folder.</summary>
internal static partial class InitCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var command = new Command("init", "Create a new encrypted repository in an empty folder.");
        CommandAction.Set(command, host, globals, RunAsync);
        return command;
    }

    private static async Task<ExitCode> RunAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var path = context.ResolveRepositoryPath();
        var credential = context.ReadNewPassword();

        var repository = await Repository.InitAsync(new LocalFileSystemBackend(path), credential, cancellationToken).ConfigureAwait(false);

        LogRepositoryCreated(context.Logger, repository.Id, path);
        await context.Host.Output.WriteLineAsync($"Created repository {repository.Id} at {path}").ConfigureAwait(false);
        await KeyCommand.WriteRecoveryKeyAsync(context.Host.Output, repository.InitialRecoveryKey!).ConfigureAwait(false);
        return ExitCode.Success;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Created repository {RepositoryId} at {RepositoryPath}")]
    private static partial void LogRepositoryCreated(ILogger logger, Guid repositoryId, string repositoryPath);
}
