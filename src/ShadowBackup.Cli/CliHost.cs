using ShadowBackup.Client;
using ShadowBackup.Contracts;

using Vss.Net;

namespace ShadowBackup.Cli;

/// <summary>Everything the CLI touches outside the process: output streams, environment and the password prompt.</summary>
internal sealed class CliHost(TextWriter output, TextWriter error, Func<string, string?> getEnvironmentVariable, IPasswordPrompt passwordPrompt)
{
    /// <summary>Normal command output (results, tables, JSON).</summary>
    public TextWriter Output { get; } = output;

    /// <summary>Errors, prompts and, with <c>--verbose</c>, structured logs.</summary>
    public TextWriter Error { get; } = error;

    public IPasswordPrompt PasswordPrompt { get; } = passwordPrompt;

    /// <summary>Where live progress is drawn (a terminal), or <see langword="null"/> when nobody watches (redirected, scripts, tests).</summary>
    public TextWriter? Progress { get; init; }

    /// <summary>What the service control manager reports about the installed service.</summary>
    public Func<InstalledServiceState> QueryInstalledService { get; init; } = InstalledService.Query;

    /// <summary>How long a call waits for the service's pipe before reporting the service unreachable.</summary>
    public TimeSpan ServiceConnectTimeout { get; init; } = ServiceChannel.DefaultConnectTimeout;

    /// <summary>The account the service must run as before anything is sent to it: LocalSystem, as installed.</summary>
    public System.Security.Principal.SecurityIdentifier ServiceAccount { get; init; } = ServiceChannel.LocalSystem;

    /// <summary>
    /// Takes the VSS shadow copies <c>backup</c> reads its sources from; <see langword="null"/> reads live files without
    /// trying (and without a warning).
    /// </summary>
    public VssRequester? ShadowCopies { get; init; }

    public string? GetEnvironmentVariable(string name) => getEnvironmentVariable(name);

    /// <summary>The password of the SMB share for <c>repo add --share-user</c>.</summary>
    public const string SharePasswordVariable = "SHADOW_BACKUP_SHARE_PASSWORD";

    /// <summary>The service's pipe name: <see cref="CliEnvironment.PipeVariable"/>, else the installed service's.</summary>
    public string ServicePipeName =>
        GetEnvironmentVariable(CliEnvironment.PipeVariable) is { Length: > 0 } pipeName ? pipeName : ServiceEndpoint.DefaultPipeName;

    public static CliHost FromConsole() =>
        new(Console.Out, Console.Error, Environment.GetEnvironmentVariable, new ConsolePasswordPrompt())
        {
            Progress = Console.IsErrorRedirected ? null : Console.Error,

            // Not the service's name: the service deletes sets recorded under its name that it does not hold.
            ShadowCopies = new VssRequester(new VssRequesterOptions { Name = "ShadowBackup.Cli" }),
        };
}

/// <summary>Environment variables the CLI reads.</summary>
internal static class CliEnvironment
{
    public const string RepositoryVariable = "SHADOW_BACKUP_REPOSITORY";
    public const string PasswordVariable = "SHADOW_BACKUP_PASSWORD";

    /// <summary>The recovery key, read only when <c>--recovery-key</c> is given.</summary>
    public const string RecoveryKeyVariable = "SHADOW_BACKUP_RECOVERY_KEY";

    /// <summary>The new password for <c>key passwd</c>.</summary>
    public const string NewPasswordVariable = "SHADOW_BACKUP_NEW_PASSWORD";

    /// <summary>The password of the SMB share for <c>repo add --share-user</c>.</summary>
    public const string SharePasswordVariable = "SHADOW_BACKUP_SHARE_PASSWORD";

    /// <summary>The service's pipe name, for talking to a side-by-side or test instance. Defaults to the installed service's.</summary>
    public const string PipeVariable = "SHADOW_BACKUP_PIPE";
}
