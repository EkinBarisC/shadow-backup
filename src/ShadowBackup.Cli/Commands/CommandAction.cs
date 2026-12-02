using System.CommandLine;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using ShadowBackup.Cli.Logging;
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
