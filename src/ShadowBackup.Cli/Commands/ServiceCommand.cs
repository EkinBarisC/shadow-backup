using System.CommandLine;
using System.Reflection;

using ShadowBackup.Contracts;

namespace ShadowBackup.Cli.Commands;

/// <summary>
/// <c>service status</c>: whether the service is reachable, its version, whether an update is available and what it is
/// running. <c>service update-check on|off</c>: turns the PC's update check on or off (administrators).
/// </summary>
internal static class ServiceCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var status = new Command("status", "Show whether the Shadow Backup service is reachable, its version and what it is running.");
        CommandAction.Set(status, host, globals, async (context, cancellationToken) =>
        {
            using var channel = context.CreateServiceChannel();
            var reply = await new ServiceInfo.ServiceInfoClient(channel).GetInfoAsync(
                ServiceConnection.Handshake(ClientVersion), cancellationToken: cancellationToken).ConfigureAwait(false);

            var output = context.Host.Output;
            var mismatch = ServiceConnection.StateAfter(reply) == ServiceConnectionState.ProtocolMismatch;
            var updates = mismatch
                ? null
                : await new Updates.UpdatesClient(channel).GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);
            await output.WriteLineAsync($"Service:   reachable on pipe {context.Host.ServicePipeName}").ConfigureAwait(false);
            await output.WriteLineAsync(updates?.Available is { } available
                ? $"Version:   {reply.Version} (update available: {available.Version})"
                : $"Version:   {reply.Version}").ConfigureAwait(false);
            if (updates is not null)
            {
                await output.WriteLineAsync($"Updates:   {UpdatesText(updates)}").ConfigureAwait(false);
            }

            if (reply.Running.Count == 0)
            {
                await output.WriteLineAsync("Running:   nothing").ConfigureAwait(false);
            }
            else
            {
                await output.WriteLineAsync("Running:").ConfigureAwait(false);
                foreach (var run in reply.Running)
                {
                    var plan = string.IsNullOrEmpty(run.PlanName) ? string.Empty : $" of plan {run.PlanName}";
                    await output.WriteLineAsync($"  {run.Kind}{plan} (run {run.RunId})").ConfigureAwait(false);
                }
            }

            if (mismatch)
            {
                throw new CliException(
                    ExitCode.Failure,
                    $"The service speaks protocol {reply.ProtocolVersion} and this CLI speaks {ServiceProtocol.Version}. Install matching versions.");
            }

            return ExitCode.Success;
        });

        var command = new Command("service", "The Shadow Backup Windows service.") { status, UpdateCheck(host, globals) };
        return command;
    }

    /// <summary>The update check's state in one line: off, or on with the last check's error or the available release's notes.</summary>
    private static string UpdatesText(UpdateStatus status) => status switch
    {
        { Enabled: false } => "off",
        { LastError.Length: > 0 } => $"checked daily; the last check failed: {status.LastError}",
        { Available: { } available } => $"checked daily; release notes of {available.Version}: {available.ReleaseNotesUrl}",
        _ => "checked daily",
    };

    private static Command UpdateCheck(CliHost host, GlobalOptions globals)
    {
        var state = new Argument<string>("state") { Description = "on or off." };
        state.AcceptOnlyFromAmong("on", "off");
        var command = new Command(
            "update-check",
            "Turn the service's daily check for a newer release on GitHub on or off for the whole PC (administrators only). Off, the service makes no requests to GitHub.")
        {
            state,
        };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var enabled = context.ParseResult.GetValue(state) == "on";
            using var channel = context.CreateServiceChannel();
            await new Updates.UpdatesClient(channel).SetEnabledAsync(new SetUpdateCheckEnabledRequest { Enabled = enabled }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await context.Host.Output.WriteLineAsync(enabled
                ? "The update check is on: the service checks GitHub for a newer release once a day."
                : "The update check is off: the service makes no requests to GitHub.").ConfigureAwait(false);
            return ExitCode.Success;
        });
        return command;
    }

    private static string ClientVersion =>
        typeof(ServiceCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
}
