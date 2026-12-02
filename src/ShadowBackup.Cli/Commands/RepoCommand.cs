using System.CommandLine;

using Google.Protobuf.Collections;

using ShadowBackup.Contracts;

namespace ShadowBackup.Cli.Commands;

/// <summary>
/// <c>repo add</c>, <c>repo list</c>, <c>repo remove</c> and <c>repo forget-key</c>: register repositories with the
/// service, which then holds their key DPAPI-protected so plans run without a password.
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
