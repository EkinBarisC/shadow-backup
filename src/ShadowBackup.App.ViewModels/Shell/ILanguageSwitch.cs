namespace ShadowBackup.App.Shell;

/// <summary>
/// Switches the language the app shows while it runs (<see cref="AppLanguage"/>): from the switch on, <see cref="IStrings"/>
/// and the window's resources read in the new language. The window is built again in it; what lives on beside the
/// window (Home's status for the tray, the tray menu) builds its text again on <see cref="Switched"/>.
/// </summary>
public interface ILanguageSwitch
{
    /// <summary>Shows the app in <paramref name="language"/> from now on; <see langword="null"/> follows Windows' display language.</summary>
    void Switch(string? language);

    /// <summary>Raised on the UI thread once the app shows its new language.</summary>
    event EventHandler? Switched;
}
