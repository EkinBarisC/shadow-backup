using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>What the app says about each <see cref="ServiceConnectionState"/>: a short title, and what to do about it.</summary>
public static class ConnectionText
{
    /// <summary>The short title of <paramref name="state"/> ("Connected", "The Shadow Backup service is not running").</summary>
    public static string Title(IStrings strings, ServiceConnectionState state)
    {
        ArgumentNullException.ThrowIfNull(strings);
        return strings.Text($"Connection_{state}_Title");
    }

    /// <summary>What the user can do about <paramref name="state"/>; empty when there is nothing to do.</summary>
    public static string Guidance(IStrings strings, ServiceConnectionState state)
    {
        ArgumentNullException.ThrowIfNull(strings);
        return state.IsProblem() ? strings.Text($"Connection_{state}_Guidance") : string.Empty;
    }

    /// <summary>Whether <paramref name="state"/> is a problem to show the user (anything but connected or connecting).</summary>
    public static bool IsProblem(this ServiceConnectionState state) =>
        state is not (ServiceConnectionState.Connected or ServiceConnectionState.Connecting);
}
