using System.CommandLine;
using System.Globalization;

using Microsoft.Extensions.Logging;

using ShadowBackup.Contracts;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>verify</c>: check that the Repository is intact, structurally or down to every byte. Never writes.</summary>
internal static partial class VerifyCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var readData = new Option<bool>("--read-data")
        {
            Description = "Also decrypt and authenticate every blob and recompute its Blob ID.",
        };
        var readDataSubset = new Option<string?>("--read-data-subset")
        {
            Description = "Like --read-data, but for a random share of the packs, for example 5%.",
        };
        var command = new Command("verify", "Check that the repository is intact. Verify never changes the repository.") { readData, readDataSubset };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var subsetText = context.ParseResult.GetValue(readDataSubset);
            var request = new VerifyRequest
            {
                ReadData = subsetText is not null || context.ParseResult.GetValue(readData),
                ReadDataSubset = subsetText is null ? 1.0 : ParseSubset(subsetText),
            };
            var lockWait = context.LockWaitSeconds;
            if (await context.ResolveServiceRepositoryAsync(cancellationToken).ConfigureAwait(false) is { } registered)
            {
                var start = new StartVerifyRequest
                {
                    Repository = registered,
                    ReadData = request.ReadData,
                    ReadDataSubset = request.ReadDataSubset,
                    LockWaitSeconds = (uint)lockWait,
                };
                var run = await RunFeed.StartAsync(context, client => client.Verify(start, cancellationToken: CancellationToken.None), cancellationToken).ConfigureAwait(false);
                return await WriteServiceResultAsync(context, run).ConfigureAwait(false);
            }

            using var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);
            var result = await repository.VerifyAsync(request, cancellationToken).ConfigureAwait(false);
            return await WriteResultAsync(context, result).ConfigureAwait(false);
        });
        return command;
    }

    /// <summary>Writes how a verify run in the service ended exactly as an in-process verify does, with the same exit code.</summary>
    internal static async Task<ExitCode> WriteServiceResultAsync(CommandContext context, FollowedRun run)
    {
        if (await RunFeed.WriteWithoutReportAsync(context, run, run.Verify is not null).ConfigureAwait(false) is { } ended)
        {
            return ended;
        }

        var report = run.Verify!;
        var summary = report.Summary ?? new Contracts.VerifySummary();
        var result = new VerifyResult(
            RunFeed.OutcomeOf(run.Run.Status),
            [.. report.Problems.Select(problem => new VerifyProblem(
                problem.Subject,
                problem.Message,
                [.. problem.Affected.Select(affected => new VerifyAffected(affected.SnapshotId, affected.Path.Length > 0 ? affected.Path : null))]))],
            new VerifySummary(
                summary.Snapshots,
                summary.IndexFiles,
                summary.Packs,
                summary.PacksDataRead,
                summary.BlobsRead,
                summary.UnreferencedPacks,
                summary.Duration?.ToTimeSpan() ?? TimeSpan.Zero),
            run.Warnings)
        {
            Error = report.Error.Length > 0 ? report.Error : null,
        };
        return await WriteResultAsync(context, result).ConfigureAwait(false);
    }

    /// <summary>Writes what verify found and returns its exit code. In-process and service runs write exactly the same.</summary>
    private static async Task<ExitCode> WriteResultAsync(CommandContext context, VerifyResult result)
    {
        var output = context.Host.Output;
        var summary = result.Summary;
        await output.WriteLineAsync(
            $"Checked {Count(summary.Snapshots, "snapshot")}, {Count(summary.IndexFiles, "index file")}, {Count(summary.Packs, "pack")} "
            + $"({summary.PacksDataRead} read in full, {Count(summary.BlobsRead, "blob")} authenticated).").ConfigureAwait(false);
        if (summary.UnreferencedPacks > 0)
        {
            await output.WriteLineAsync(
                $"{Count(summary.UnreferencedPacks, "pack")} no index lists (left by an interrupted run; prune removes them).").ConfigureAwait(false);
        }

        foreach (var problem in result.Problems)
        {
            LogProblem(context.Logger, problem.Subject, problem.Message, problem.Affected.Count);
            await output.WriteLineAsync($"problem: {problem.Subject}: {problem.Message}").ConfigureAwait(false);
            foreach (var affected in problem.Affected)
            {
                await output.WriteLineAsync(
                    affected.Path is null
                        ? $"  affects snapshot {affected.SnapshotId} (all of it)"
                        : $"  affects snapshot {affected.SnapshotId}: {affected.Path}").ConfigureAwait(false);
            }
        }

        await context.WriteWarningsAsync(result.Warnings).ConfigureAwait(false);
        if (result.IsIntact)
        {
            await output.WriteLineAsync("No problems found.").ConfigureAwait(false);
        }

        return await context.ExitCodeForAsync(
            result.Outcome,
            result.Error is { } error
                ? $"Verify could not read the repository: {error}"
                : $"Verify found {Count(result.Problems.Count, "problem")}.").ConfigureAwait(false);
    }

    /// <summary>Parses <c>5%</c> or <c>5</c> (percent) into a share above 0 and at most 1.</summary>
    private static double ParseSubset(string text)
    {
        var number = text.Trim().TrimEnd('%');
        return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) && percent > 0 && percent <= 100
            ? percent / 100
            : throw CliException.Usage($"--read-data-subset must be a percentage above 0 and at most 100, for example 5%; got '{text}'.");
    }

    private static string Count(long count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    [LoggerMessage(Level = LogLevel.Warning, Message = "Verify problem: {Subject}: {Problem} ({AffectedCount} affected)")]
    private static partial void LogProblem(ILogger logger, string subject, string problem, int affectedCount);
}
