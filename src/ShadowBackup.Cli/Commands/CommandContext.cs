using System.CommandLine;

using Microsoft.Extensions.Logging;

using ShadowBackup.Storage;
using ShadowBackup.Windows;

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

    /// <summary>
    /// Opens the repository at <see cref="ResolveRepositoryPath"/> with <see cref="ReadCredential"/>, waiting for
    /// conflicting locks as long as <c>--lock-wait</c> says.
    /// </summary>
    public async Task<Repository> OpenRepositoryAsync(CancellationToken cancellationToken)
    {
        var lockWait = ParseResult.GetValue(globals.LockWait);
        if (lockWait < 0)
        {
            throw CliException.Usage("--lock-wait must not be negative.");
        }

        var repository = await Repository.OpenAsync(new LocalFileSystemBackend(ResolveRepositoryPath()), ReadCredential(), cancellationToken).ConfigureAwait(false);
        repository.LockWaitTimeout = TimeSpan.FromSeconds(lockWait);
        repository.FileSystem = WindowsFileSystemMetadata.Instance;
        return repository;
    }

    /// <summary>
    /// The credential that unlocks an existing repository: the recovery key when <c>--recovery-key</c> is given
    /// (from the environment, else prompted), otherwise the password (<see cref="ReadPassword"/>).
    /// </summary>
    public Credential ReadCredential()
    {
        if (!ParseResult.GetValue(globals.UseRecoveryKey))
        {
            return ReadPassword();
        }

        var text = NonEmpty(Host.GetEnvironmentVariable(CliEnvironment.RecoveryKeyVariable))
            ?? Prompt("Recovery key: ", CliEnvironment.RecoveryKeyVariable);
        try
        {
            return Credential.FromRecoveryKey(text);
        }
        catch (FormatException ex)
        {
            throw new CliException(ExitCode.Failure, ex.Message);
        }
    }

    /// <summary>The password of an existing repository: from the environment, else one echo-free prompt.</summary>
    public Credential ReadPassword() =>
        Credential.FromPassword(PasswordFromEnvironment(CliEnvironment.PasswordVariable) ?? Prompt("Repository password: ", CliEnvironment.PasswordVariable));

    /// <summary>A new password: from <paramref name="environmentVariable"/>, else typed twice at echo-free prompts.</summary>
    public Credential ReadNewPassword(string environmentVariable = CliEnvironment.PasswordVariable)
    {
        if (PasswordFromEnvironment(environmentVariable) is { } fromEnvironment)
        {
            return Credential.FromPassword(fromEnvironment);
        }

        var password = Prompt("New repository password: ", environmentVariable);
        if (password != Prompt("Confirm password: ", environmentVariable))
        {
            throw new CliException(ExitCode.Failure, "The passwords do not match.");
        }

        return Credential.FromPassword(password);
    }

    private string? PasswordFromEnvironment(string variable) => NonEmpty(Host.GetEnvironmentVariable(variable));

    private string Prompt(string prompt, string environmentVariable)
    {
        var secret = Host.PasswordPrompt.ReadPassword(prompt)
            ?? throw CliException.Usage($"Nothing given and no interactive console to ask. Set {environmentVariable}.");
        return secret.Length > 0 ? secret : throw new CliException(ExitCode.Failure, $"{prompt.TrimEnd(' ', ':')} must not be empty.");
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
