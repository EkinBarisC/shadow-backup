using Grpc.Core;

using ShadowBackup.Contracts;

namespace ShadowBackup.Service.Rpc;

/// <summary>Refusals several RPCs share, each with its English message and its stable code (<see cref="ServiceMessageCodes"/>).</summary>
internal static class Refusals
{
    public static string RepositoryNotRegisteredMessage(string name) => $"No repository named '{name}' is registered with the service.";

    /// <summary>NotFound: no repository is registered under <paramref name="name"/> (a name or an ID).</summary>
    public static RpcException RepositoryNotRegistered(string name) =>
        ErrorDetailTrailer.Refusal(StatusCode.NotFound, ServiceMessageCodes.RepositoryNotRegistered, RepositoryNotRegisteredMessage(name), name);

    /// <summary>A field's error with its stable code.</summary>
    public static FieldViolation Violation(string field, string message, string code, string value = "", params string[] args)
    {
        var violation = new FieldViolation { Field = field, Value = value, Message = message, Code = code };
        violation.Args.AddRange(args);
        return violation;
    }

    /// <summary><paramref name="refusal"/> with the code of its status message added.</summary>
    public static RpcException WithCode(this RpcException refusal, string code, params string[] args)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        // The trailers of an exception built without any are the shared, read-only Metadata.Empty: copy them.
        var trailers = new Metadata();
        foreach (var entry in refusal.Trailers)
        {
            trailers.Add(entry);
        }

        return new RpcException(refusal.Status, ErrorDetailTrailer.With(trailers, code, args));
    }
}
