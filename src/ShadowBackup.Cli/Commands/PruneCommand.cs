using System.CommandLine;
using System.Globalization;

using Microsoft.Extensions.Logging;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>prune</c>: reclaim the space of data no remaining Snapshot references.</summary>
internal static partial class PruneCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var wasteThreshold = new Option<string?>("--waste-threshold")
        {
            Description = "Repack a partly used pack only when more than this share of it is unused, for example 25%. Default 10%.",
        };
        var dryRun = new Option<bool>("--dry-run")
        {
            Description = "Report how much space would be freed and rewritten without changing anything.",
        };
        var command = new Command(
            "prune",
            "Delete data no snapshot references and repack partly used packs. Run it after forget. New indexes are written before anything is deleted, so an interruption never harms a kept snapshot.")
        {
            wasteThreshold, dryRun,
        };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var thresholdText = context.ParseResult.GetValue(wasteThreshold);
            var request = new PruneRequest
            {
                WasteThreshold = thresholdText is null ? PruneRequest.DefaultWasteThreshold : ParseThreshold(thresholdText),
                DryRun = context.ParseResult.GetValue(dryRun),
            };
            using var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);

            var result = await repository.PruneAsync(request, cancellationToken).ConfigureAwait(false);

            var summary = result.Summary;
            LogPruned(context.Logger, result.Outcome, summary.PacksDeleted, summary.PacksRepacked, summary.PacksWritten, summary.UnreferencedPacksDeleted, summary.BytesFreed, result.DryRun);
            await context.WriteWarningsAsync(result.Warnings).ConfigureAwait(false);
            if (result.Outcome is RunOutcome.Cancelled or RunOutcome.Failed)
            {
                // Safe by design: the next prune finishes the job.
                return await context.ExitCodeForAsync(result.Outcome, $"Prune failed; run it again to finish: {result.Error}").ConfigureAwait(false);
            }

            var output = context.Host.Output;
            var verb = result.DryRun ? "would be " : "";
            await output.WriteLineAsync($"{Count(summary.Snapshots, "snapshot")} kept, {Count(summary.Packs, "pack")} found.").ConfigureAwait(false);
            await output.WriteLineAsync(
                $"{Count(summary.PacksDeleted, "unused pack")} {verb}deleted, {Count(summary.PacksRepacked, "partly used pack")} {verb}repacked into {summary.PacksWritten}, "
                + $"{Count(summary.UnreferencedPacksDeleted, "unreferenced pack")} {verb}deleted.").ConfigureAwait(false);
            var bytes = $"{BackupCommand.Bytes(summary.BytesFreed)}, rewrote {BackupCommand.Bytes(summary.BytesRepacked)}.";
            await output.WriteLineAsync(result.DryRun ? $"Dry run: would free {bytes.Replace("rewrote", "rewrite", StringComparison.Ordinal)}" : $"Freed {bytes}").ConfigureAwait(false);
            return result.Outcome == RunOutcome.CompletedWithWarnings ? ExitCode.CompletedWithWarnings : ExitCode.Success;
        });
        return command;
    }

    /// <summary>Parses <c>10%</c> or <c>10</c> (percent) into a share from 0 to 1.</summary>
    private static double ParseThreshold(string text)
    {
        var number = text.Trim().TrimEnd('%');
        return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) && percent >= 0 && percent <= 100
            ? percent / 100
            : throw CliException.Usage($"--waste-threshold must be a percentage from 0 to 100, for example 10%; got '{text}'.");
    }

    private static string Count(long count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    [LoggerMessage(Level = LogLevel.Information, Message = "Prune ended {Outcome}: {Deleted} packs deleted, {Repacked} repacked into {Written}, {Unreferenced} unreferenced deleted, {BytesFreed} bytes freed (dry run: {DryRun})")]
    private static partial void LogPruned(ILogger logger, RunOutcome outcome, int deleted, int repacked, int written, int unreferenced, long bytesFreed, bool dryRun);
}
