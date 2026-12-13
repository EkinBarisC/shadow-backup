using System.Collections.Concurrent;

using Grpc.AspNetCore.Server;
using Grpc.Core;
using Grpc.Core.Interceptors;

using Microsoft.Extensions.DependencyInjection;

using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>
/// A service-side gRPC interceptor that records the permissions option of every restore the app asks for. It also tells
/// the app its user is an administrator, so the option is offered on an ordinary (non-elevated) test leg, and clears the
/// option before the service sees it, so the service does not refuse what only an administrator may ask.
/// </summary>
internal sealed class RestoreOptionsRecorder : Interceptor
{
    private readonly ConcurrentQueue<bool> _securityDescriptors;

    public RestoreOptionsRecorder(ConcurrentQueue<bool> securityDescriptors) => _securityDescriptors = securityDescriptors;

    /// <summary>Adds a recorder to the service that appends each restore's permissions option to <paramref name="into"/>.</summary>
    public static void Install(IServiceCollection services, ConcurrentQueue<bool> into) =>
        services.Configure<GrpcServiceOptions>(options => options.Interceptors.Add<RestoreOptionsRecorder>(into));

    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        var response = await continuation(request, context).ConfigureAwait(false);
        if (response is GetInfoReply info)
        {
            info.CallerIsAdministrator = true;
        }

        return response;
    }

    public override Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context, ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        if (request is StartRestoreRequest restore)
        {
            _securityDescriptors.Enqueue(restore.RestoreSecurityDescriptors);
            restore.RestoreSecurityDescriptors = false;
        }

        return continuation(request, responseStream, context);
    }
}
