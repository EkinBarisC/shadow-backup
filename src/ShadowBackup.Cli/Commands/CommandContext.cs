using System.CommandLine;

using Microsoft.Extensions.Logging;

namespace ShadowBackup.Cli.Commands;

/// <summary>What a command handler needs: the parsed command line, the host, a logger and the shared resolution rules.</summary>
internal sealed class CommandContext(CliHost host, ParseResult parseResult, GlobalOptions globals, ILogger logger)
{
    public CliHost Host { get; } = host;

    public ParseResult ParseResult { get; } = parseResult;

    public ILogger Logger { get; } = logger;

    /// <summary>The repository folder from <c>--repo</c>, else the environment.</summary>
    public string ResolveRepositoryPath() =>
        NonEmpty(ParseResult.GetValue(globals.Repository))
        ?? NonEmpty(Host.GetEnvironmentVariable(CliEnvironment.RepositoryVariable))
        ?? throw CliException.Usage($"No repository given. Use --repo or set {CliEnvironment.RepositoryVariable}.");

    /// <summary>The password of an existing repository: from the environment, else one echo-free prompt.</summary>
    public Credential ReadPassword() =>
        Credential.FromPassword(PasswordFromEnvironment() ?? Prompt("Repository password: "));

    /// <summary>A new password: from the environment, else typed twice at echo-free prompts.</summary>
    public Credential ReadNewPassword()
    {
        if (PasswordFromEnvironment() is { } fromEnvironment)
        {
            return Credential.FromPassword(fromEnvironment);
        }

        var password = Prompt("New repository password: ");
        if (password != Prompt("Confirm password: "))
        {
            throw new CliException(ExitCode.Failure, "The passwords do not match.");
        }

        return Credential.FromPassword(password);
    }

    private string? PasswordFromEnvironment() => NonEmpty(Host.GetEnvironmentVariable(CliEnvironment.PasswordVariable));

    private string Prompt(string prompt)
    {
        var password = Host.PasswordPrompt.ReadPassword(prompt)
            ?? throw CliException.Usage($"No password given and no interactive console to ask for one. Set {CliEnvironment.PasswordVariable}.");
        return password.Length > 0 ? password : throw new CliException(ExitCode.Failure, "The password must not be empty.");
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
