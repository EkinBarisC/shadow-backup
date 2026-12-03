using System.CommandLine;

using Grpc.Core;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using ShadowBackup.Cli.Logging;
using ShadowBackup.Contracts;
using ShadowBackup.Storage;

namespace ShadowBackup.Cli.Commands;

/// <summary>
/// Runs a command handler with the shared conventions: logging set up from <c>--verbose</c>, expected failures
/// rendered as one-line messages, stack traces only in verbose logs, and outcomes mapped to <see cref="ExitCode"/>.
/// </summary>
internal static partial class CommandAction
{
    public static void Set(Command command, CliHost host, GlobalOptions globals, Func<CommandContext, CancellationToken, Task<ExitCode>> handler) =>
        command.SetAction(async (parseResult, cancellationToken) =>
            (int)await RunAsync(command.Name, host, parseResult, globals, handler, cancellationToken).ConfigureAwait(false));

    private static async Task<ExitCode> RunAsync(
        string commandName,
        CliHost host,
        ParseResult parseResult,
        GlobalOptions globals,
        Func<CommandContext, CancellationToken, Task<ExitCode>> handler,
        CancellationToken cancellationToken)
    {
        var verbose = parseResult.GetValue(globals.Verbose);
        using var loggerFactory = verbose
            ? LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug).AddProvider(new JsonLinesLoggerProvider(host.Error)))
            : NullLoggerFactory.Instance;
        var logger = loggerFactory.CreateLogger($"ShadowBackup.Cli.{commandName}");

        LogCommandStarted(logger, commandName);
        try
        {
            using var context = new CommandContext(host, parseResult, globals, logger);
            var exitCode = await handler(context, cancellationToken).ConfigureAwait(false);
            LogCommandFinished(logger, commandName, exitCode);
            return exitCode;
        }
        catch (CliException ex)
        {
            return await FailAsync(host, logger, ex, ex.ExitCode, ex.Message).ConfigureAwait(false);
        }
        catch (RepositoryException ex)
        {
            return await FailAsync(host, logger, ex, ExitCode.Failure, ex.Message).ConfigureAwait(false);
        }
        catch (RpcException ex) when (ServiceChannel.ClassifyFailure(ex) is var failure && failure != ServiceConnectionFailure.None)
        {
            return await FailAsync(host, logger, ex, ExitCode.Failure, ServiceUnreachableMessage(failure, host)).ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.PermissionDenied or StatusCode.NotFound or StatusCode.InvalidArgument
            or StatusCode.AlreadyExists or StatusCode.FailedPrecondition or StatusCode.Unauthenticated)
        {
            // The service refused the call and said why (a permission error, an unknown repository, a wrong password).
            return await FailAsync(host, logger, ex, ExitCode.Failure, ex.Status.Detail).ConfigureAwait(false);
        }
        catch (StorageConnectionException ex)
        {
            // An unreachable share or refused credentials: the message says what to fix.
            return await FailAsync(host, logger, ex, ExitCode.Failure, ex.Message).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            return await FailAsync(host, logger, ex, ExitCode.Cancelled, "Cancelled.").ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The CLI boundary turns every unexpected failure into a message and an exit code.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var hint = verbose ? string.Empty : " Run with --verbose for details.";
            return await FailAsync(host, logger, ex, ExitCode.Failure, $"Unexpected error: {ex.Message}{hint}").ConfigureAwait(false);
        }
    }

    /// <summary>Why the service could not be reached, and what to do about it.</summary>
    private static string ServiceUnreachableMessage(ServiceConnectionFailure failure, CliHost host)
    {
        if (failure == ServiceConnectionFailure.AccessDenied)
        {
            return $"Access to the Shadow Backup service was denied: your account is not in the \"{ServiceEndpoint.UsersGroupName}\" group. "
                + "Ask an administrator to add it, then sign out and back in.";
        }

        if (failure == ServiceConnectionFailure.NotTheService)
        {
            return $"Refused to talk to the process serving pipe {host.ServicePipeName}: it is not the Shadow Backup service "
                + "(it does not run as the service account), so nothing was sent to it. Make sure the real service is running.";
        }

        return host.QueryInstalledService() switch
        {
            InstalledServiceState.NotInstalled =>
                "The Shadow Backup service is not installed. Install it first (in a development checkout: scripts/dev-setup.ps1, elevated), "
                + "or work on a repository folder without it: add --offline.",
            InstalledServiceState.Running =>
                $"The Shadow Backup service is running but does not answer on pipe {host.ServicePipeName}.",
            var state =>
                $"The Shadow Backup service is not running (it is {state.ToString().ToLowerInvariant()}). Start it with: sc.exe start {ServiceEndpoint.ServiceName}",
        };
    }

    private static async Task<ExitCode> FailAsync(CliHost host, ILogger logger, Exception exception, ExitCode exitCode, string message)
    {
        LogCommandFailed(logger, exitCode, exception);
        await host.Error.WriteLineAsync($"error: {message}").ConfigureAwait(false);
        return exitCode;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Command {Command} started")]
    private static partial void LogCommandStarted(ILogger logger, string command);

    [LoggerMessage(Level = LogLevel.Information, Message = "Command {Command} finished with {ExitCode}")]
    private static partial void LogCommandFinished(ILogger logger, string command, ExitCode exitCode);

    [LoggerMessage(Level = LogLevel.Error, Message = "Command failed with {ExitCode}")]
    private static partial void LogCommandFailed(ILogger logger, ExitCode exitCode, Exception exception);
}
