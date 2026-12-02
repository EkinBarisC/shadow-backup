using System.IO.Pipes;
using System.Security.Principal;

using Grpc.Core;
using Grpc.Net.Client;

namespace ShadowBackup.Contracts;

/// <summary>
/// Opens a gRPC channel to the service over its named pipe. Every client (the CLI, later the app) connects through
/// here, so the pipe is always opened with <see cref="TokenImpersonationLevel.Impersonation"/>: the service can then
/// identify the caller and act as them (ADR 0007, ADR 0008).
/// </summary>
public static class ServiceChannel
{
    /// <summary>How long a connection attempt waits for the pipe by default.</summary>
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A channel to the service listening on <paramref name="pipeName"/> on this machine. The pipe is opened lazily, on
    /// the first call. When it cannot be opened that call fails with an <see cref="RpcException"/>, and
    /// <see cref="ClassifyFailure"/> says why.
    /// </summary>
    public static GrpcChannel Create(string pipeName, TimeSpan? connectTimeout = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        var timeout = connectTimeout ?? DefaultConnectTimeout;
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellationToken) =>
            {
                var pipe = new NamedPipeClientStream(
                    ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.WriteThrough, TokenImpersonationLevel.Impersonation);
                try
                {
                    await pipe.ConnectAsync(timeout, cancellationToken).ConfigureAwait(false);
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
                case UnauthorizedAccessException:
                    return ServiceConnectionFailure.AccessDenied;
                case TimeoutException:
                    return ServiceConnectionFailure.NotListening;
            }
        }

        return ServiceConnectionFailure.None;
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
}
