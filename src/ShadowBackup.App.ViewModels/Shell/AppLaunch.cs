namespace ShadowBackup.App.Shell;

/// <summary>
/// How this process of the app runs, from its command line and elevation: the tray app (one per session; the sign-in
/// entry starts it with <see cref="TrayArgument"/>, hidden in the tray) or, when elevated, a window-only instance with no
/// tray and no toasts (elevated processes cannot show toasts, ADR 0011).
/// </summary>
/// <param name="StartInTray">Started with <see cref="TrayArgument"/>: no window until the user opens it.</param>
/// <param name="HasTray">Not elevated: it has the tray icon and shows toasts.</param>
public sealed record AppLaunch(bool StartInTray, bool HasTray)
{
    /// <summary>The argument the sign-in entry starts the app with.</summary>
    public const string TrayArgument = "--tray";

    /// <summary>
    /// The key the one instance per session registers under; a second launch with the same key activates the first.
    /// An elevated instance has its own, so "Restart as administrator" is not redirected to the tray app.
    /// </summary>
    public string InstanceKey => HasTray ? "ShadowBackup.Tray" : "ShadowBackup.Elevated";

    /// <summary>Whether the window shows at start: always, except for the tray app started in the tray.</summary>
    public bool ShowsWindowAtStart => !(StartInTray && HasTray);

    public static AppLaunch Of(IEnumerable<string> arguments, bool isElevated) =>
        new(arguments.Contains(TrayArgument, StringComparer.OrdinalIgnoreCase), !isElevated);
}
