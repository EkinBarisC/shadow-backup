using System.CommandLine;
using System.Reflection;

using ShadowBackup.Contracts;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>service status</c>: whether the service is reachable, its version and what it is running.</summary>
internal static class ServiceCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var status = new Command("status", "Show whether the Shadow Backup service is reachable, its version and what it is running.");
        CommandAction.Set(status, host, globals, async (context, cancellationToken) =>
        {
            using var channel = context.CreateServiceChannel();
            var reply = await new ServiceInfo.ServiceInfoClient(channel).GetInfoAsync(
                new GetInfoRequest { ProtocolVersion = ServiceProtocol.Version, ClientVersion = ClientVersion },
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var output = context.Host.Output;
            await output.WriteLineAsync($"Service:   reachable on pipe {context.Host.ServicePipeName}").ConfigureAwait(false);
            await output.WriteLineAsync($"Version:   {reply.Version}").ConfigureAwait(false);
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

            if (reply.ProtocolVersion != ServiceProtocol.Version)
            {
                throw new CliException(
                    ExitCode.Failure,
                    $"The service speaks protocol {reply.ProtocolVersion} and this CLI speaks {ServiceProtocol.Version}. Install matching versions.");
            }

            return ExitCode.Success;
        });

        var command = new Command("service", "The Shadow Backup Windows service.") { status };
        return command;
    }

    private static string ClientVersion =>
        typeof(ServiceCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
}
