using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;

using Grpc.Core;
using Grpc.Net.Client;

namespace ShadowBackup.Contracts;

/// <summary>
/// Opens a gRPC channel to the service over its named pipe. Every client (the CLI, later the app) connects through
/// here, so the pipe is always opened with <see cref="TokenImpersonationLevel.Impersonation"/>: the service can then
/// identify the caller and act as them (ADR 0007, ADR 0008). Before anything is sent the server must prove it is the
/// service: the pipe must be owned by the service account, which no standard user can make a pipe's owner. Only the
/// service account may create instances of the running service's pipe, but while the service is stopped anyone could
/// serve a pipe by that name.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ServiceChannel
{
    /// <summary>How long a connection attempt waits for the pipe by default.</summary>
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>LocalSystem: the account the installed service runs as, and the pipe owner clients expect by default.</summary>
    public static SecurityIdentifier LocalSystem { get; } = new(WellKnownSidType.LocalSystemSid, null);

    /// <summary>
    /// A channel to the service listening on <paramref name="pipeName"/> on this machine. The pipe is opened lazily, on
    /// the first call. When it cannot be opened, or is not served by <paramref name="serviceAccount"/>, that call fails
    /// with an <see cref="RpcException"/>, and <see cref="ClassifyFailure"/> says why.
    /// </summary>
    /// <param name="pipeName">The pipe the service listens on.</param>
    /// <param name="connectTimeout">How long to wait for the pipe; <see cref="DefaultConnectTimeout"/> when omitted.</param>
    /// <param name="serviceAccount">
    /// The account the service runs as: <see cref="LocalSystem"/> when omitted, as installed. Tests that host the service
    /// in their own process pass their own account.
    /// </param>
    public static GrpcChannel Create(string pipeName, TimeSpan? connectTimeout = null, SecurityIdentifier? serviceAccount = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        var timeout = connectTimeout ?? DefaultConnectTimeout;
        var expected = serviceAccount ?? LocalSystem;
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellationToken) =>
            {
                var pipe = new NamedPipeClientStream(
                    ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.WriteThrough, TokenImpersonationLevel.Impersonation);
                try
                {
                    await pipe.ConnectAsync(timeout, cancellationToken).ConfigureAwait(false);
                    VerifyServer(pipe, pipeName, expected);
                    return pipe;
                }
                catch
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            },
        };

        // The host name is never resolved: every connection goes through the pipe above.
        return GrpcChannel.ForAddress("http://shadow-backup", new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true });
    }

    /// <summary>What kept the call that threw <paramref name="exception"/> from reaching the service, if anything.</summary>
    public static ServiceConnectionFailure ClassifyFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (Exception? current = exception; current is not null; current = Inner(current))
        {
            switch (current)
            {
                case UntrustedServiceException:
                    return ServiceConnectionFailure.NotTheService;
                case UnauthorizedAccessException:
                    return ServiceConnectionFailure.AccessDenied;
                case TimeoutException:
                    return ServiceConnectionFailure.NotListening;
            }
        }

        return ServiceConnectionFailure.None;
    }

    /// <summary>Throws <see cref="UntrustedServiceException"/> unless <paramref name="serviceAccount"/> owns the pipe.</summary>
    private static void VerifyServer(NamedPipeClientStream pipe, string pipeName, SecurityIdentifier serviceAccount)
    {
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner != serviceAccount)
        {
            throw new UntrustedServiceException(pipeName, owner, serviceAccount);
        }
    }

    private static Exception? Inner(Exception exception) =>
        exception is RpcException { Status.DebugException: { } debug } ? debug : exception.InnerException;
}

/// <summary>Why a call could not reach the service.</summary>
public enum ServiceConnectionFailure
{
    /// <summary>The call reached the service, or failed for another reason.</summary>
    None,

    /// <summary>Nothing answered on the pipe in time: the service is not installed, not running, or listens elsewhere.</summary>
    NotListening,

    /// <summary>The pipe exists but its ACL refused this account, which is not in "Shadow Backup Users".</summary>
    AccessDenied,

    /// <summary>The pipe is served by another account than the service's (a stand-in for the service); nothing was sent.</summary>
    NotTheService,
}

/// <summary>The pipe's server is not the service account, so the client sent it nothing.</summary>
[SupportedOSPlatform("windows")]
public sealed class UntrustedServiceException(string pipeName, SecurityIdentifier? owner, SecurityIdentifier serviceAccount)
    : IOException($"Pipe {pipeName} is served by {owner?.Value ?? "an unknown account"}, not the service account {serviceAccount.Value}.");
