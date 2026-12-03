using System.CommandLine;
using System.Globalization;

using Microsoft.Extensions.Logging;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>locks</c>: list the repository's locks, or remove one left behind by a crashed process.</summary>
internal static partial class LocksCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var remove = new Option<string?>("--remove")
        {
            Description = "Remove the lock with this ID (or a unique prefix). Only stale locks, unless --force is given.",
            HelpName = "id",
        };
        var force = new Option<bool>("--force")
        {
            Description = "With --remove: also remove a lock that is not stale. Only do this if its holder is certainly not running.",
        };
        var command = new Command("locks", "List the repository's locks, or remove a stale one.") { remove, force };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var output = context.Host.Output;
            var idOrPrefix = context.ParseResult.GetValue(remove);
            if (idOrPrefix is null && context.ParseResult.GetValue(force))
            {
                throw CliException.Usage("--force only applies together with --remove.");
            }

            using var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);
            if (idOrPrefix is not null)
            {
                var removed = await repository.RemoveLockAsync(idOrPrefix, context.ParseResult.GetValue(force), cancellationToken).ConfigureAwait(false);
                LogLockRemoved(context.Logger, removed.Id, removed.Host, removed.Pid, removed.Operation);
                await output.WriteLineAsync($"Removed lock {removed.Id} ({removed.Operation}, process {removed.Pid} on {removed.Host}).").ConfigureAwait(false);
                return ExitCode.Success;
            }

            var locks = await repository.ListLocksAsync(cancellationToken).ConfigureAwait(false);
            if (locks.Count == 0)
            {
                await output.WriteLineAsync("No locks.").ConfigureAwait(false);
                return ExitCode.Success;
            }

            await output.WriteLineAsync($"{"ID",-12}  {"Type",-9}  {"Operation",-9}  {"Host",-15}  {"PID",7}  {"Refreshed (UTC)",-19}  Status").ConfigureAwait(false);
            foreach (var info in locks)
            {
                var refreshed = info.Refreshed.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                await output.WriteLineAsync(
                    $"{info.Id[..12],-12}  {(info.Exclusive ? "exclusive" : "shared"),-9}  {info.Operation,-9}  {info.Host,-15}  {info.Pid,7}  {refreshed,-19}  {Status(info)}").ConfigureAwait(false);
            }

            return ExitCode.Success;
        });
        return command;
    }

    private static string Status(LockInfo info) => (info.IsStale, info.IsHolderGone) switch
    {
        (true, true) => "stale, process gone",
        (true, false) => "stale",
        (false, true) => "active, process gone",
        _ => "active",
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed lock {LockId} ({Operation}, process {Pid} on {Host})")]
    private static partial void LogLockRemoved(ILogger logger, string lockId, string host, int pid, string operation);
}
