using Grpc.Core;

namespace ShadowBackup.Contracts;

/// <summary>
/// The field errors of a refused request (<see cref="FieldViolations"/>), carried in a binary trailer beside the status
/// message, so a client shows each one on the field that failed.
/// </summary>
public static class FieldViolationTrailer
{
    public const string Key = "shadowbackup-field-violations-bin";

    /// <summary>A refusal with <paramref name="code"/> and <paramref name="message"/> that names its <paramref name="violations"/>.</summary>
    public static RpcException Refusal(StatusCode code, string message, params FieldViolation[] violations)
    {
        var all = new FieldViolations();
        all.Violations.AddRange(violations);
        return new RpcException(new Status(code, message), new Metadata { { Key, Google.Protobuf.MessageExtensions.ToByteArray(all) } });
    }

    /// <summary>The field errors <paramref name="exception"/> carries; empty when it names none.</summary>
    public static IReadOnlyList<FieldViolation> Of(RpcException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var entry = exception.Trailers.Get(Key);
        return entry is { IsBinary: true } ? FieldViolations.Parser.ParseFrom(entry.ValueBytes).Violations : [];
    }
}

/// <summary>The <see cref="FieldViolation.Field"/> names of a <see cref="PlanDefinition"/>.</summary>
public static class PlanFields
{
    public const string Name = "name";
    public const string Sources = "sources";
    public const string Excludes = "excludes";
    public const string Repository = "repository";
    public const string Triggers = "triggers";
    public const string Retention = "retention";
    public const string Conditions = "conditions";
}

/// <summary>The <see cref="FieldViolation.Field"/> names of an <see cref="AddRepositoryRequest"/>.</summary>
public static class RepositoryFields
{
    /// <summary>
    /// "Create a new repository" was asked for where one already is: the client can offer to attach it instead, with
    /// its password or recovery key.
    /// </summary>
    public const string Init = "init";
}
