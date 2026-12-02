using System.CommandLine;

using Microsoft.Extensions.Logging;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>key passwd</c> and <c>key recovery</c>: manage the credentials that unlock a repository. No data is re-encrypted.</summary>
internal static partial class KeyCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var passwd = new Command(
            "passwd",
            $"Change the repository password. The new password comes from {CliEnvironment.NewPasswordVariable}, else it is prompted twice.");
        CommandAction.Set(passwd, host, globals, ChangePasswordAsync);

        var recovery = new Command("recovery", "Generate a new recovery key and invalidate the old one.");
        CommandAction.Set(recovery, host, globals, RotateRecoveryKeyAsync);

        return new Command("key", "Manage the password and the recovery key.") { passwd, recovery };
    }

    /// <summary>Writes the recovery key block shown by <c>init</c> and <c>key recovery</c>.</summary>
    public static async Task WriteRecoveryKeyAsync(TextWriter output, RecoveryKey recoveryKey)
    {
        await output.WriteLineAsync().ConfigureAwait(false);
        await output.WriteLineAsync("Recovery key (shown only once; write it down and keep it somewhere safe):").ConfigureAwait(false);
        await output.WriteLineAsync().ConfigureAwait(false);
        await output.WriteLineAsync($"    {recoveryKey.ToDisplayString()}").ConfigureAwait(false);
        await output.WriteLineAsync().ConfigureAwait(false);
        await output.WriteLineAsync("It opens the repository if you forget the password. Without both, the repository cannot be read.").ConfigureAwait(false);
    }

    private static async Task<ExitCode> ChangePasswordAsync(CommandContext context, CancellationToken cancellationToken)
    {
        using var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);
        var newPassword = context.ReadNewPassword(CliEnvironment.NewPasswordVariable);

        await repository.ChangePasswordAsync(newPassword, cancellationToken).ConfigureAwait(false);

        LogPasswordChanged(context.Logger, repository.Id);
        await context.Host.Output.WriteLineAsync("Password changed. The old password no longer opens the repository.").ConfigureAwait(false);
        return ExitCode.Success;
    }

    private static async Task<ExitCode> RotateRecoveryKeyAsync(CommandContext context, CancellationToken cancellationToken)
    {
        using var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);

        var recoveryKey = await repository.RotateRecoveryKeyAsync(cancellationToken).ConfigureAwait(false);

        LogRecoveryKeyRotated(context.Logger, repository.Id);
        await context.Host.Output.WriteLineAsync("New recovery key generated. The old recovery key no longer opens the repository.").ConfigureAwait(false);
        await WriteRecoveryKeyAsync(context.Host.Output, recoveryKey).ConfigureAwait(false);
        return ExitCode.Success;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Changed the password of repository {RepositoryId}")]
    private static partial void LogPasswordChanged(ILogger logger, Guid repositoryId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rotated the recovery key of repository {RepositoryId}")]
    private static partial void LogRecoveryKeyRotated(ILogger logger, Guid repositoryId);
}
