using System.CommandLine;

using Microsoft.Extensions.Logging;

using ShadowBackup.Contracts;

namespace ShadowBackup.Cli.Commands;

/// <summary>
/// <c>init</c>: create a new encrypted repository in an empty folder, through the service (which registers it), or in
/// this process with <c>--offline</c>.
/// </summary>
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
        if (!context.IsOffline)
        {
            return await InitInServiceAsync(context, path, cancellationToken).ConfigureAwait(false);
        }

        var credential = context.ReadNewPassword();

        using var repository = await Repository.InitAsync(context.OpenBackend(path), credential, cancellationToken).ConfigureAwait(false);

        LogRepositoryCreated(context.Logger, repository.Id, path);
        await context.Host.Output.WriteLineAsync($"Created repository {repository.Id} at {path}").ConfigureAwait(false);
        await KeyCommand.WriteRecoveryKeyAsync(context.Host.Output, repository.InitialRecoveryKey!).ConfigureAwait(false);
        return ExitCode.Success;
    }

    /// <summary>
    /// Creates the repository through the service, which registers it (under its folder's name) and holds its key from
    /// then on. The output is M1's; the registration is noted on standard error.
    /// </summary>
    private static async Task<ExitCode> InitInServiceAsync(CommandContext context, string path, CancellationToken cancellationToken)
    {
        if (!CommandContext.IsPath(path.Trim()))
        {
            throw CliException.Usage($"init creates a repository in a folder; give its path, not '{path}'.");
        }

        var request = new AddRepositoryRequest { Path = Path.GetFullPath(path.Trim()), Init = true, Password = context.ReadNewPasswordText() };
        using var channel = context.CreateServiceChannel();
        var reply = await new Repositories.RepositoriesClient(channel).AddAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);

        var repository = reply.Repository;
        await context.Host.Output.WriteLineAsync($"Created repository {repository.Id} at {path}").ConfigureAwait(false);
        await context.Host.Error.WriteLineAsync($"Registered it with the service as {repository.Name}; the service holds its key.").ConfigureAwait(false);
        await KeyCommand.WriteRecoveryKeyAsync(context.Host.Output, RecoveryKey.Parse(reply.RecoveryKey)).ConfigureAwait(false);
        return ExitCode.Success;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Created repository {RepositoryId} at {RepositoryPath}")]
    private static partial void LogRepositoryCreated(ILogger logger, Guid repositoryId, string repositoryPath);
}
