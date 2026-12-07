using System.Globalization;

namespace ShadowBackup.App.Shell;

/// <summary>
/// The languages the app is translated into, and the user's choice among them (<see cref="AppSettings.Language"/>;
/// <see langword="null"/> follows Windows). The saved choice applies when the app starts, before any window or text is
/// made, and a new choice applies at once (<see cref="ILanguageSwitch"/>): resources load in that language, while dates,
/// times and numbers keep following the user's regional format.
/// </summary>
public static class AppLanguage
{
    public const string English = "en-US";

    public const string Turkish = "tr-TR";

    /// <summary><paramref name="language"/> when the app has it; <see langword="null"/> (follow Windows) otherwise.</summary>
    public static string? Supported(string? language) => language is English or Turkish ? language : null;

    /// <summary>
    /// Makes <paramref name="language"/>, when supported, the UI culture of the calling thread and of every thread that
    /// does not set its own; with none chosen, Windows' display language (<paramref name="windows"/>) applies again.
    /// </summary>
    public static void ApplyUiCulture(string? language, CultureInfo windows)
    {
        ArgumentNullException.ThrowIfNull(windows);
        if (Supported(language) is { } chosen)
        {
            var culture = CultureInfo.GetCultureInfo(chosen);
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }
        else
        {
            CultureInfo.DefaultThreadCurrentUICulture = null;
            CultureInfo.CurrentUICulture = windows;
        }
    }
}
