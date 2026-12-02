using System.CommandLine;
using System.Globalization;
using System.Text.Json;

using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;

using ShadowBackup.Contracts;

namespace ShadowBackup.Cli.Commands;

/// <summary>
/// <c>repo add</c>, <c>repo list</c>, <c>repo remove</c> and <c>repo forget-key</c>: register repositories with the
/// service, which then holds their key DPAPI-protected so plans run without a password. <c>repo maintenance</c> shows
/// and changes when the service prunes and verifies a repository on its own.
/// </summary>
internal static class RepoCommand
{
    public static Command Create(CliHost host, GlobalOptions globals) =>
        new("repo", "Register repositories with the Shadow Backup service.")
        {
            Add(host, globals),
            List(host, globals),
            Remove(host, globals),
            ForgetKey(host, globals),
            Maintenance(host, globals),
        };

    private static Command Add(CliHost host, GlobalOptions globals)
    {
        var path = new Argument<string>("path") { Description = @"The destination folder: a local or external disk path, or a share (\\nas\backups\pc)." };
        var name = new Option<string?>("--name") { Description = "The name to register it under. Default: the folder's name." };
        var init = new Option<bool>("--init") { Description = "Create a new repository in the (empty) folder instead of attaching an existing one." };
        var shareUser = new Option<string?>("--share-user")
        {
            Description = $"Connect the share as this account (DOMAIN\\user). Its password comes from {CliEnvironment.SharePasswordVariable}, else it is prompted. Default: the computer account.",
        };
        var command = new Command(
            "add",
            "Register a repository with the service: unlock an existing one with its password (or --recovery-key), or create one with --init.")
        {
            path, name, init, shareUser,
        };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var request = new AddRepositoryRequest
            {
                Path = Path.IsPathFullyQualified(context.ParseResult.GetValue(path)!)
                    ? context.ParseResult.GetValue(path)!
                    : Path.GetFullPath(context.ParseResult.GetValue(path)!),
                Name = context.ParseResult.GetValue(name) ?? string.Empty,
                Init = context.ParseResult.GetValue(init),
            };
            if (request.Init)
            {
                request.Password = context.ReadNewPasswordText();
            }
            else if (context.UsesRecoveryKey)
            {
                request.RecoveryKey = context.ReadRecoveryKeyText();
            }
            else
            {
                request.Password = context.ReadPasswordText();
            }

            if (context.ParseResult.GetValue(shareUser) is { Length: > 0 } user)
            {
                request.ShareCredential = new ShareCredential { UserName = user, Password = context.ReadSharePassword() };
            }

            using var channel = context.CreateServiceChannel();
            var reply = await new Repositories.RepositoriesClient(channel).AddAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);

            var repository = reply.Repository;
            var output = context.Host.Output;
            if (request.Init)
            {
                await output.WriteLineAsync($"Created repository {repository.Id} at {repository.Path}").ConfigureAwait(false);
            }

            await output.WriteLineAsync(reply.AlreadyRegistered
                ? $"Repository {repository.Name} was already registered; the service holds its key again."
                : $"Registered it as {repository.Name}. The service holds its key, so plans run into it without a password.").ConfigureAwait(false);
            if (reply.RecoveryKey.Length > 0)
            {
                await KeyCommand.WriteRecoveryKeyAsync(output, RecoveryKey.Parse(reply.RecoveryKey)).ConfigureAwait(false);
            }

            return ExitCode.Success;
        });
        return command;
    }

    private static Command List(CliHost host, GlobalOptions globals)
    {
        var json = new Option<bool>("--json") { Description = "Write the list as JSON to standard output." };
        var command = new Command("list", "List the repositories registered with the service.") { json };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            using var channel = context.CreateServiceChannel();
            var reply = await new Repositories.RepositoriesClient(channel).ListAsync(new ListRepositoriesRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);

            if (context.ParseResult.GetValue(json))
            {
                await context.Host.Output.WriteLineAsync(ToJson(reply.Repositories)).ConfigureAwait(false);
            }
            else
            {
                await WriteTableAsync(context.Host.Output, reply.Repositories).ConfigureAwait(false);
            }

            return ExitCode.Success;
        });
        return command;
    }

    private static Command Remove(CliHost host, GlobalOptions globals)
    {
        var repository = RepositoryArgument();
        var command = new Command("remove", "Unregister a repository and delete its stored key. Its data is not touched. Administrators only.") { repository };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            using var channel = context.CreateServiceChannel();
            var reply = await new Repositories.RepositoriesClient(channel).RemoveAsync(
                new RemoveRepositoryRequest { Repository = context.ParseResult.GetValue(repository)! }, cancellationToken: cancellationToken).ConfigureAwait(false);

            await context.Host.Output.WriteLineAsync(
                $"Removed repository {reply.Repository.Name} from the service. Its data at {reply.Repository.Path} was not touched.").ConfigureAwait(false);
            return ExitCode.Success;
        });
        return command;
    }

    private static Command ForgetKey(CliHost host, GlobalOptions globals)
    {
        var repository = RepositoryArgument();
        var command = new Command(
            "forget-key",
            "Delete the key the service holds for a repository, revoking unattended access. 'repo add' with the password stores it again.")
        {
            repository,
        };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            using var channel = context.CreateServiceChannel();
            var reply = await new Repositories.RepositoriesClient(channel).ForgetKeyAsync(
                new ForgetKeyRequest { Repository = context.ParseResult.GetValue(repository)! }, cancellationToken: cancellationToken).ConfigureAwait(false);

            await context.Host.Output.WriteLineAsync(
                $"The service no longer holds the key of repository {reply.Repository.Name}. Runs into it fail until it is added again with its password.").ConfigureAwait(false);
            return ExitCode.Success;
        });
        return command;
    }

    private static Command Maintenance(CliHost host, GlobalOptions globals)
    {
        var repository = RepositoryArgument();
        var pruneEvery = Interval("--prune-every", "Days between prunes");
        var verifyEvery = Interval("--verify-every", "Days between structural verifies");
        var dataVerifyEvery = Interval("--data-verify-every", "Days between data verifies (a verify that also reads a sample of the packs)");
        var dataVerifyPercent = new Option<int?>("--data-verify-percent") { Description = "The share of packs a data verify reads, in percent (1 to 100).", HelpName = "percent" };
        var notOnBattery = new Option<bool?>("--not-on-battery") { Description = "Maintenance waits while the PC is on battery; 'false' turns it off." };
        var json = new Option<bool>("--json") { Description = "Write the schedule as JSON to standard output." };
        var command = new Command(
            "maintenance",
            "Show when the service prunes and verifies a repository on its own (maintenance runs). With options, change it: administrators only.")
        {
            repository, pruneEvery, verifyEvery, dataVerifyEvery, dataVerifyPercent, notOnBattery, json,
        };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var parse = context.ParseResult;
            using var channel = context.CreateServiceChannel();
            var client = new Repositories.RepositoriesClient(channel);
            var name = parse.GetValue(repository)!;
            var info = await client.GetMaintenanceAsync(new GetMaintenanceRequest { Repository = name }, cancellationToken: cancellationToken).ConfigureAwait(false);

            var changed = info.Schedule.Clone();
            ApplyInterval(parse, pruneEvery, days => changed.PruneEveryDays = days);
            ApplyInterval(parse, verifyEvery, days => changed.VerifyEveryDays = days);
            ApplyInterval(parse, dataVerifyEvery, days => changed.DataVerifyEveryDays = days);
            if (parse.GetValue(dataVerifyPercent) is { } percent)
            {
                changed.DataVerifyPercent = percent is >= 1 and <= 100
                    ? (uint)percent
                    : throw CliException.Usage($"--data-verify-percent takes 1 to 100, not {percent}.");
            }

            if (parse.GetValue(notOnBattery) is { } battery)
            {
                changed.NotOnBattery = battery;
            }

            if (!changed.Equals(info.Schedule))
            {
                info = await client.SetMaintenanceAsync(
                    new SetMaintenanceRequest { Repository = name, Schedule = changed }, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (parse.GetValue(json))
            {
                await context.Host.Output.WriteLineAsync(MaintenanceJson(info)).ConfigureAwait(false);
            }
            else
            {
                await WriteMaintenanceAsync(context.Host.Output, info).ConfigureAwait(false);
            }

            return ExitCode.Success;
        });
        return command;
    }

    private static Option<string?> Interval(string name, string description) => new(name)
    {
        Description = $"{description}, such as '7d' or '2w'; 'never' turns it off.",
        HelpName = "days|never",
    };

    private static void ApplyInterval(ParseResult parse, Option<string?> option, Action<uint> set)
    {
        if (parse.GetValue(option) is not { } text)
        {
            return;
        }

        var trimmed = text.Trim();
        if (trimmed.Equals("never", StringComparison.OrdinalIgnoreCase))
        {
            set(0);
            return;
        }

        if (trimmed.Length >= 2
            && uint.TryParse(trimmed.AsSpan(0, trimmed.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            && count > 0)
        {
            switch (char.ToLowerInvariant(trimmed[^1]))
            {
                case 'd':
                    set(count);
                    return;
                case 'w':
                    set(count * 7);
                    return;
            }
        }

        throw CliException.Usage($"{option.Name} takes days or weeks, such as '7d' or '2w', or 'never'; not '{text}'.");
    }

    private static async Task WriteMaintenanceAsync(TextWriter output, MaintenanceInfo info)
    {
        var schedule = info.Schedule;
        await output.WriteLineAsync($"Repository:   {info.Repository.Name}").ConfigureAwait(false);
        await output.WriteLineAsync($"Prune:        {Every(schedule.PruneEveryDays, info.NextPruneAt)}").ConfigureAwait(false);
        await output.WriteLineAsync($"Verify:       {Every(schedule.VerifyEveryDays, info.NextVerifyAt)}").ConfigureAwait(false);
        var sample = schedule.DataVerifyEveryDays == 0 ? string.Empty : $", reads {schedule.DataVerifyPercent}% of the packs";
        await output.WriteLineAsync($"Data verify:  {Every(schedule.DataVerifyEveryDays, info.NextDataVerifyAt)}{sample}").ConfigureAwait(false);
        var conditions = schedule.NotOnBattery ? "not on battery" : "none";
        var waiting = info.WaitingForConditions ? " (waiting for AC power)" : string.Empty;
        await output.WriteLineAsync($"Conditions:   {conditions}{waiting}").ConfigureAwait(false);
    }

    private static string Every(uint days, Timestamp? next)
    {
        if (days == 0)
        {
            return "never";
        }

        var every = days switch
        {
            1 => "every day",
            7 => "every week",
            _ when days % 7 == 0 => $"every {days / 7} weeks",
            _ => $"every {days} days",
        };
        return next is null ? every : $"{every}, next {next.ToDateTimeOffset().ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// The <c>--json</c> shape of <c>repo maintenance</c>:
    /// <c>{ repository: { id, name }, pruneEveryDays | null, verifyEveryDays | null, dataVerifyEveryDays | null,
    /// dataVerifyPercent, notOnBattery, nextPruneAt | null, nextVerifyAt | null, nextDataVerifyAt | null,
    /// waitingForConditions }</c> (a null interval is never). Keep it stable: scripts depend on it.
    /// </summary>
    private static string MaintenanceJson(MaintenanceInfo info) => CliJson.Write(writer =>
    {
        var schedule = info.Schedule;
        writer.WriteStartObject();
        writer.WriteStartObject("repository");
        writer.WriteString("id", info.Repository.Id);
        writer.WriteString("name", info.Repository.Name);
        writer.WriteEndObject();
        WriteDays(writer, "pruneEveryDays", schedule.PruneEveryDays);
        WriteDays(writer, "verifyEveryDays", schedule.VerifyEveryDays);
        WriteDays(writer, "dataVerifyEveryDays", schedule.DataVerifyEveryDays);
        writer.WriteNumber("dataVerifyPercent", schedule.DataVerifyPercent);
        writer.WriteBoolean("notOnBattery", schedule.NotOnBattery);
        WriteTime(writer, "nextPruneAt", info.NextPruneAt);
        WriteTime(writer, "nextVerifyAt", info.NextVerifyAt);
        WriteTime(writer, "nextDataVerifyAt", info.NextDataVerifyAt);
        writer.WriteBoolean("waitingForConditions", info.WaitingForConditions);
        writer.WriteEndObject();
    });

    private static void WriteDays(Utf8JsonWriter writer, string name, uint days)
    {
        if (days == 0)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteNumber(name, days);
        }
    }

    private static void WriteTime(Utf8JsonWriter writer, string name, Timestamp? time)
    {
        if (time is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, time.ToDateTimeOffset());
        }
    }

    private static Argument<string> RepositoryArgument() => new("repository") { Description = "The repository's registered name or ID." };

    private static async Task WriteTableAsync(TextWriter output, RepeatedField<RepositoryInfo> repositories)
    {
        if (repositories.Count > 0)
        {
            var rows = repositories.Select(repository => new[]
            {
                repository.Name,
                repository.Id[..8],
                DestinationName(repository.DestinationKind),
                repository.KeyStored ? "stored" : "forgotten",
                repository.Path,
            });
            await TextTable.WriteAsync(output, ["Name", "ID", "Destination", "Key", "Path"], rows).ConfigureAwait(false);
        }

        await output.WriteLineAsync(repositories.Count == 1 ? "1 repository" : $"{repositories.Count} repositories").ConfigureAwait(false);
    }

    /// <summary>
    /// The <c>--json</c> shape: an array, by name, of
    /// <c>{ id, name, destination: "local" | "external" | "smb", path, keyStored, hasShareCredential, ownerSid }</c>.
    /// Keep it stable: scripts depend on it.
    /// </summary>
    private static string ToJson(RepeatedField<RepositoryInfo> repositories) => CliJson.Write(writer =>
    {
        writer.WriteStartArray();
        foreach (var repository in repositories)
        {
            writer.WriteStartObject();
            writer.WriteString("id", repository.Id);
            writer.WriteString("name", repository.Name);
            writer.WriteString("destination", DestinationName(repository.DestinationKind));
            writer.WriteString("path", repository.Path);
            writer.WriteBoolean("keyStored", repository.KeyStored);
            writer.WriteBoolean("hasShareCredential", repository.HasShareCredential);
            writer.WriteString("ownerSid", repository.OwnerSid);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    });

    private static string DestinationName(DestinationKind kind) => kind switch
    {
        DestinationKind.Local => "local",
        DestinationKind.External => "external",
        DestinationKind.Smb => "smb",
        _ => "unknown",
    };
}
