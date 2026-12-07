using System.Reflection;

using Grpc.Core;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Runs;

namespace ShadowBackup.Service.Rpc;

/// <summary><c>ServiceInfo</c>: the handshake every client makes first.</summary>
internal sealed partial class ServiceInfoRpc(RunCoordinator coordinator, ILogger<ServiceInfoRpc> logger) : ServiceInfo.ServiceInfoBase
{
    /// <summary>The product version without the source-revision suffix ("0.1.0", not "0.1.0+abc123").</summary>
    public static string ProductVersion { get; } = ReadProductVersion();

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override Task<GetInfoReply> GetInfo(GetInfoRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (request.ProtocolVersion != ServiceProtocol.Version)
        {
            LogProtocolMismatch(logger, request.ClientVersion, request.ProtocolVersion, ServiceProtocol.Version);
        }

        // A standard user sees only their own runs; an administrator sees every run.
        var caller = Caller.Of(context);
        var reply = new GetInfoReply { Version = ProductVersion, ProtocolVersion = ServiceProtocol.Version, CallerIsAdministrator = caller.IsAdministrator };
        reply.Running.AddRange(coordinator.Active
            .Where(run => caller.MaySee(run.OwnerSid))
            .OrderBy(run => run.Started.StartedAt)
            .Select(run => new ActiveRun { RunId = run.Id.ToString("D"), Kind = run.Started.Kind.ToString().ToLowerInvariant(), PlanName = run.Started.PlanName ?? string.Empty }));
        return Task.FromResult(reply);
    }

    private static string ReadProductVersion()
    {
        var informational = typeof(ServiceInfoRpc).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        // The SemVer core: a CI build's pre-release suffix ("-ci.42") and the commit ("+sha") are not part of it.
        var end = informational.IndexOfAny(['-', '+']);
        return end < 0 ? informational : informational[..end];
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Client {ClientVersion} speaks protocol {ClientProtocol}; the service speaks {ServiceProtocol}")]
    private static partial void LogProtocolMismatch(ILogger logger, string clientVersion, uint clientProtocol, uint serviceProtocol);
}
