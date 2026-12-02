using System.Security.Principal;

using Grpc.Core;
using Grpc.Core.Interceptors;

using Microsoft.AspNetCore.Connections.Features;

namespace ShadowBackup.Service.Authorization;

/// <summary>
/// The single authorization layer (ADR 0008). For every call it resolves the caller from the named pipe (SID, groups and
/// an impersonation token), enforces the handler's <see cref="AuthorizeCallerAttribute"/> and logs every refusal,
/// including the owner checks handlers make themselves. A handler that declares no requirement is refused: the
/// layer fails closed.
/// </summary>
internal sealed partial class AuthorizationInterceptor(ILogger<AuthorizationInterceptor> logger) : Interceptor
{
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        using var caller = Authorize(context);
        try
        {
            return await continuation(request, context).ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.PermissionDenied && LogRefusal(context, caller, ex.Status.Detail))
        {
            throw;
        }
    }

    public override async Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream, ServerCallContext context, ClientStreamingServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        using var caller = Authorize(context);
        try
        {
            return await continuation(requestStream, context).ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.PermissionDenied && LogRefusal(context, caller, ex.Status.Detail))
        {
            throw;
        }
    }

    public override async Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context, ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        using var caller = Authorize(context);
        try
        {
            await continuation(request, responseStream, context).ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.PermissionDenied && LogRefusal(context, caller, ex.Status.Detail))
        {
            throw;
        }
    }

    public override async Task DuplexStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream, IServerStreamWriter<TResponse> responseStream, ServerCallContext context, DuplexStreamingServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        using var caller = Authorize(context);
        try
        {
            await continuation(requestStream, responseStream, context).ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.PermissionDenied && LogRefusal(context, caller, ex.Status.Detail))
        {
            throw;
        }
    }

    /// <summary>Resolves the caller, checks the handler's requirement and attaches the caller to the call.</summary>
    private Caller Authorize(ServerCallContext context)
    {
        var caller = ResolveCaller(context);
        try
        {
            var declared = context.GetHttpContext().GetEndpoint()?.Metadata.GetMetadata<AuthorizeCallerAttribute>();
            if (declared is null)
            {
                LogUndeclared(logger, context.Method);
                throw Refuse(context, caller, $"Permission denied: {context.Method} declares no authorization requirement, so nobody may call it.");
            }

            if (declared.Requirement == CallerRequirement.Administrator && !caller.IsAdministrator)
            {
                var action = declared.Action ?? $"Calling {context.Method}";
                throw Refuse(
                    context,
                    caller,
                    $"Permission denied: {action} requires an administrator. Run the command from an elevated prompt with an account in Administrators.");
            }

            caller.AttachTo(context);
            return caller;
        }
        catch
        {
            caller.Dispose();
            throw;
        }
    }

    private RpcException Refuse(ServerCallContext context, Caller caller, string message)
    {
        LogRefusal(context, caller, message);
        return new RpcException(new Status(StatusCode.PermissionDenied, message));
    }

    /// <summary>Logs a refused call. Returns <see langword="false"/> so it can sit in an exception filter.</summary>
    private bool LogRefusal(ServerCallContext context, Caller caller, string reason)
    {
        LogRefused(logger, context.Method, caller.Sid.Value, caller.IsAdministrator, reason);
        return false;
    }

    /// <summary>The account at the other end of the call's named pipe, with an impersonation token for it.</summary>
    private static Caller ResolveCaller(ServerCallContext context)
    {
        var pipe = context.GetHttpContext().Features.Get<IConnectionNamedPipeFeature>()?.NamedPipe
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "The call did not arrive over the service's named pipe."));

        WindowsIdentity? identity = null;
        pipe.RunAsClient(() => identity = WindowsIdentity.GetCurrent(TokenAccessLevels.MaximumAllowed));
        return new Caller(identity ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "The caller's identity could not be resolved.")));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused {Method} for {CallerSid} (administrator: {IsAdministrator}): {Reason}")]
    private static partial void LogRefused(ILogger logger, string method, string callerSid, bool isAdministrator, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "RPC handler {Method} declares no authorization requirement; every call to it is refused")]
    private static partial void LogUndeclared(ILogger logger, string method);
}
