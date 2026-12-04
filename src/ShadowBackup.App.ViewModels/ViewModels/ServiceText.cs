using Grpc.Core;

using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// The service's messages in the user's language: a message whose code this app knows (<see cref="ServiceMessageCodes"/>)
/// is shown from resource <c>Service_{code}</c>, filled with the message's args; any other (no code, or a newer service's
/// code) is shown in the service's English, so nothing is ever hidden.
/// </summary>
public static class ServiceText
{
    /// <summary>The resource key of <paramref name="code"/>'s text.</summary>
    public static string KeyOf(string code) => "Service_" + code;

    /// <summary><paramref name="english"/>, or its translation when <paramref name="code"/> is known.</summary>
    public static string Localize(IStrings strings, string code, IEnumerable<string> args, string english)
    {
        ArgumentNullException.ThrowIfNull(strings);
        return code.Length > 0 && ServiceMessageCodes.All.Contains(code)
            ? strings.Format(KeyOf(code), [.. args])
            : english;
    }

    /// <summary>A run's warning.</summary>
    public static string Of(IStrings strings, RunWarning warning)
    {
        ArgumentNullException.ThrowIfNull(warning);
        return Localize(strings, warning.Code, warning.Args, warning.Message);
    }

    /// <summary>Why a run Failed, was Skipped or Interrupted; empty when it has no error.</summary>
    public static string ErrorOf(IStrings strings, RunInfo run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return run.Error.Length == 0 ? string.Empty : Localize(strings, run.ErrorCode, run.ErrorArgs, run.Error);
    }

    /// <summary>More about what started a run (it waited for idle as long as its plan allows); empty for nothing more.</summary>
    public static string TriggerDetailsOf(IStrings strings, RunInfo run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return run.TriggerDetails.Length == 0 ? string.Empty : Localize(strings, run.TriggerDetailsCode, run.TriggerDetailsArgs, run.TriggerDetails);
    }

    /// <summary>A refusal's message.</summary>
    public static string Of(IStrings strings, RpcException refusal)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        return ErrorDetailTrailer.Of(refusal) is { } detail
            ? Localize(strings, detail.Code, detail.Args, refusal.Status.Detail)
            : refusal.Status.Detail;
    }

    /// <summary>A field's error.</summary>
    public static string Of(IStrings strings, FieldViolation violation)
    {
        ArgumentNullException.ThrowIfNull(violation);
        return Localize(strings, violation.Code, violation.Args, violation.Message);
    }
}
