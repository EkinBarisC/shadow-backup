using System.Reflection;

using Grpc.Core;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;

namespace ShadowBackup.Service.Rpc;

/// <summary><c>ServiceInfo</c>: the handshake every client makes first.</summary>
internal sealed partial class ServiceInfoRpc(ILogger<ServiceInfoRpc> logger) : ServiceInfo.ServiceInfoBase
{
    /// <summary>The product version without the source-revision suffix ("0.1.0", not "0.1.0+abc123").</summary>
    public static string ProductVersion { get; } = ReadProductVersion();

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override Task<GetInfoReply> GetInfo(GetInfoRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ProtocolVersion != ServiceProtocol.Version)
        {
            LogProtocolMismatch(logger, request.ClientVersion, request.ProtocolVersion, ServiceProtocol.Version);
        }

        return Task.FromResult(new GetInfoReply { Version = ProductVersion, ProtocolVersion = ServiceProtocol.Version });
    }

    private static string ReadProductVersion()
    {
        var informational = typeof(ServiceInfoRpc).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? informational : informational[..plus];
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Client {ClientVersion} speaks protocol {ClientProtocol}; the service speaks {ServiceProtocol}")]
    private static partial void LogProtocolMismatch(ILogger logger, string clientVersion, uint clientProtocol, uint serviceProtocol);
}
