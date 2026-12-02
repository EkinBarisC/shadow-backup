using System.CommandLine;

using Grpc.Net.Client;

using Microsoft.Extensions.Logging;

using ShadowBackup.Contracts;
using ShadowBackup.Storage;
using ShadowBackup.Windows;

namespace ShadowBackup.Cli.Commands;

/// <summary>
/// What a command handler needs: the parsed command line, the host, a logger and the shared resolution rules.
/// Disposing it releases the storage backends it opened (an SMB share connected for the command).
/// </summary>
internal sealed class CommandContext(CliHost host, ParseResult parseResult, GlobalOptions globals, ILogger logger) : IDisposable
{
    private readonly List<IDisposable> _backends = [];

    public CliHost Host { get; } = host;

    public ParseResult ParseResult { get; } = parseResult;

    public ILogger Logger { get; } = logger;

    /// <summary>Writes each warning of a run to standard error.</summary>
    public async Task WriteWarningsAsync(IEnumerable<RunWarning> warnings)
    {
        foreach (var warning in warnings)
        {
            await Host.Error.WriteLineAsync(warning.Path is null ? $"warning: {warning.Message}" : $"warning: {warning.Path}: {warning.Message}").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The exit code for a run's outcome. For a Cancelled or Failed run it also writes the error:
    /// <paramref name="failure"/> for Failed.
    /// </summary>
    public async Task<ExitCode> ExitCodeForAsync(RunOutcome outcome, string failure)
    {
        switch (outcome)
        {
            case RunOutcome.Succeeded:
                return ExitCode.Success;
            case RunOutcome.CompletedWithWarnings:
                return ExitCode.CompletedWithWarnings;
            case RunOutcome.Cancelled:
                await Host.Error.WriteLineAsync("error: Cancelled.").ConfigureAwait(false);
                return ExitCode.Cancelled;
            default:
                await Host.Error.WriteLineAsync($"error: {failure}").ConfigureAwait(false);
                return ExitCode.Failure;
        }
    }

    /// <summary>
    /// A channel to the service. A call that cannot reach it throws an <see cref="Grpc.Core.RpcException"/> that
    /// <see cref="CommandAction"/> turns into a message saying why (not installed, not running, not a member).
    /// </summary>
    public GrpcChannel CreateServiceChannel() => ServiceChannel.Create(Host.ServicePipeName, Host.ServiceConnectTimeout);

    /// <summary>The repository folder from <c>--repo</c>, else the environment.</summary>
    public string ResolveRepositoryPath() =>
        NonEmpty(ParseResult.GetValue(globals.Repository))
        ?? NonEmpty(Host.GetEnvironmentVariable(CliEnvironment.RepositoryVariable))
        ?? throw CliException.Usage($"No repository given. Use --repo or set {CliEnvironment.RepositoryVariable}.");

    /// <summary><c>--repo</c> as given on the command line (not the environment); <see langword="null"/> when absent.</summary>
    public string? ExplicitRepository => NonEmpty(ParseResult.GetValue(globals.Repository));

    /// <summary>
    /// The repository registered with the service that <c>--repo</c> (else the environment) names by its registered
    /// name or ID; <see langword="null"/> when it names a folder instead (a path: drive, separator or leading dot), which
    /// the command opens itself.
    /// </summary>
    public string? ResolveRegisteredRepository()
    {
        var repository = ResolveRepositoryPath().Trim();
        var isPath = Path.IsPathRooted(repository)
            || repository.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, Path.VolumeSeparatorChar]) >= 0
            || repository.StartsWith('.');
        return isPath ? null : repository;
    }

    /// <summary><c>--lock-wait</c>: seconds to wait for a conflicting lock.</summary>
    public int LockWaitSeconds
    {
        get
        {
            var lockWait = ParseResult.GetValue(globals.LockWait);
            return lockWait >= 0 ? lockWait : throw CliException.Usage("--lock-wait must not be negative.");
        }
    }

    /// <summary>
    /// Opens the repository at <see cref="ResolveRepositoryPath"/> with <see cref="ReadCredential"/>, waiting for
    /// conflicting locks as long as <c>--lock-wait</c> says.
    /// </summary>
    public async Task<Repository> OpenRepositoryAsync(CancellationToken cancellationToken)
    {
        var lockWait = LockWaitSeconds;
        var repository = await Repository.OpenAsync(OpenBackend(ResolveRepositoryPath()), ReadCredential(), cancellationToken).ConfigureAwait(false);
        repository.LockWaitTimeout = TimeSpan.FromSeconds(lockWait);
        repository.FileSystem = WindowsFileSystemMetadata.Instance;
        repository.Logger = Logger;
        return repository;
    }

    /// <summary>
    /// The storage backend for a repository folder: the SMB backend for a UNC path (<c>\\nas\backups\pc</c>, connected
    /// with the current account), else the local backend.
    /// </summary>
    /// <exception cref="StorageConnectionException">The share cannot be reached or refuses the current account.</exception>
    public IStorageBackend OpenBackend(string path)
    {
        if (!SmbStorageBackend.IsUncPath(path))
        {
            return new LocalFileSystemBackend(path);
        }

        var backend = SmbStorageBackend.Connect(path);
        _backends.Add(backend);
        return backend;
    }

    public void Dispose()
    {
        foreach (var backend in _backends)
        {
            backend.Dispose();
        }

        _backends.Clear();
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

        var text = ReadRecoveryKeyText();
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
    public Credential ReadPassword() => Credential.FromPassword(ReadPasswordText());

    /// <summary>A new password: from <paramref name="environmentVariable"/>, else typed twice at echo-free prompts.</summary>
    public Credential ReadNewPassword(string environmentVariable = CliEnvironment.PasswordVariable) =>
        Credential.FromPassword(ReadNewPasswordText(environmentVariable));

    /// <summary>The text of <see cref="ReadPassword"/>, for a request to the service.</summary>
    public string ReadPasswordText() =>
        PasswordFromEnvironment(CliEnvironment.PasswordVariable) ?? Prompt("Repository password: ", CliEnvironment.PasswordVariable);

    /// <summary>The text of <see cref="ReadNewPassword"/>, for a request to the service.</summary>
    public string ReadNewPasswordText(string environmentVariable = CliEnvironment.PasswordVariable)
    {
        if (PasswordFromEnvironment(environmentVariable) is { } fromEnvironment)
        {
            return fromEnvironment;
        }

        var password = Prompt("New repository password: ", environmentVariable);
        if (password != Prompt("Confirm password: ", environmentVariable))
        {
            throw new CliException(ExitCode.Failure, "The passwords do not match.");
        }

        return password;
    }

    /// <summary>The recovery key as typed: from the environment, else one echo-free prompt.</summary>
    public string ReadRecoveryKeyText() =>
        NonEmpty(Host.GetEnvironmentVariable(CliEnvironment.RecoveryKeyVariable)) ?? Prompt("Recovery key: ", CliEnvironment.RecoveryKeyVariable);

    /// <summary>Whether <c>--recovery-key</c> was given: unlock with the recovery key instead of the password.</summary>
    public bool UsesRecoveryKey => ParseResult.GetValue(globals.UseRecoveryKey);

    /// <summary>The password of an SMB share: from the environment, else one echo-free prompt.</summary>
    public string ReadSharePassword() =>
        PasswordFromEnvironment(CliEnvironment.SharePasswordVariable) ?? Prompt("Share password: ", CliEnvironment.SharePasswordVariable);

    private string? PasswordFromEnvironment(string variable) => NonEmpty(Host.GetEnvironmentVariable(variable));

    private string Prompt(string prompt, string environmentVariable)
    {
        var secret = Host.PasswordPrompt.ReadPassword(prompt)
            ?? throw CliException.Usage($"Nothing given and no interactive console to ask. Set {environmentVariable}.");
        return secret.Length > 0 ? secret : throw new CliException(ExitCode.Failure, $"{prompt.TrimEnd(' ', ':')} must not be empty.");
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
