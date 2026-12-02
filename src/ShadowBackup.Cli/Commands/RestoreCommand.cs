using System.CommandLine;

using Microsoft.Extensions.Logging;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>restore</c>: write a whole Snapshot into an empty target folder.</summary>
internal static partial class RestoreCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var snapshot = new Argument<string>("snapshot")
        {
            Description = "The snapshot ID, or a prefix of it that matches exactly one snapshot.",
        };
        var target = new Option<string>("--target", "-t")
        {
            Description = "An empty or not yet existing folder to restore into.",
            Required = true,
        };
        var command = new Command("restore", "Restore a whole snapshot into an empty folder.") { snapshot, target };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);
            var request = new RestoreRequest(context.ParseResult.GetValue(snapshot)!, context.ParseResult.GetValue(target)!);

            var result = await repository.RestoreAsync(request, cancellationToken).ConfigureAwait(false);

            LogRestored(context.Logger, result.SnapshotId, request.TargetPath, result.Summary.BytesWritten);
            foreach (var warning in result.Warnings)
            {
                await context.Host.Error.WriteLineAsync($"warning: {warning.Path}: {warning.Message}").ConfigureAwait(false);
            }

            var summary = result.Summary;
            await context.Host.Output.WriteLineAsync($"Restored snapshot {result.SnapshotId} to {request.TargetPath}").ConfigureAwait(false);
            await context.Host.Output.WriteLineAsync(
                $"Files: {summary.Files}  Folders: {summary.Dirs}  Written: {BackupCommand.Bytes(summary.BytesWritten)}").ConfigureAwait(false);
            return result.Outcome == RunOutcome.Succeeded ? ExitCode.Success : ExitCode.CompletedWithWarnings;
        });
        return command;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Restored snapshot {SnapshotId} to {TargetPath} ({BytesWritten} bytes)")]
    private static partial void LogRestored(ILogger logger, string snapshotId, string targetPath, long bytesWritten);
}
