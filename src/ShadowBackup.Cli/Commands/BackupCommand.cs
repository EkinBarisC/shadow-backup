using System.CommandLine;
using System.Globalization;

using Microsoft.Extensions.Logging;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>backup</c>: store one or more folders or files as a new Snapshot.</summary>
internal static partial class BackupCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var sources = new Argument<string[]>("sources")
        {
            Description = "Folders or files to back up. Each becomes a top-level entry of the snapshot, named after its last path segment.",
            Arity = ArgumentArity.OneOrMore,
        };
        var tags = new Option<string[]>("--tag")
        {
            Description = "A label to store with the snapshot. Repeat for several.",
            AllowMultipleArgumentsPerToken = false,
        };
        var excludes = new Option<string[]>("--exclude", "-e")
        {
            Description = "A path pattern never to back up, e.g. '**/node_modules' or '*.tmp' (case-insensitive; * within a segment, ** across segments). Repeat for several.",
            AllowMultipleArgumentsPerToken = false,
        };
        var command = new Command("backup", "Back up folders or files into a new snapshot.") { sources, tags, excludes };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);
            var request = new BackupRequest(context.ParseResult.GetValue(sources) ?? [])
            {
                Tags = context.ParseResult.GetValue(tags) ?? [],
                Excludes = context.ParseResult.GetValue(excludes) ?? [],
            };

            var result = await repository.BackupAsync(request, cancellationToken).ConfigureAwait(false);

            LogSnapshotSaved(context.Logger, result.SnapshotId, result.Outcome, result.Summary.BytesRead, result.Summary.BytesAdded);
            foreach (var warning in result.Warnings)
            {
                await context.Host.Error.WriteLineAsync($"warning: {warning.Path}: {warning.Message}").ConfigureAwait(false);
            }

            var summary = result.Summary;
            await context.Host.Output.WriteLineAsync($"Snapshot {result.SnapshotId} saved").ConfigureAwait(false);
            await context.Host.Output.WriteLineAsync(
                $"Files: {summary.Files}  Folders: {summary.Dirs}  Read: {Bytes(summary.BytesRead)}  Added: {Bytes(summary.BytesAdded)}  " +
                $"Warnings: {summary.Warnings}  Duration: {summary.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s").ConfigureAwait(false);
            return result.Outcome == RunOutcome.Succeeded ? ExitCode.Success : ExitCode.CompletedWithWarnings;
        });
        return command;
    }

    /// <summary>Human-readable binary size, e.g. <c>1.5 MiB</c>.</summary>
    internal static string Bytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{value.ToString("0.0", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Saved snapshot {SnapshotId} ({Outcome}); read {BytesRead} bytes, added {BytesAdded} bytes")]
    private static partial void LogSnapshotSaved(ILogger logger, string snapshotId, RunOutcome outcome, long bytesRead, long bytesAdded);
}
