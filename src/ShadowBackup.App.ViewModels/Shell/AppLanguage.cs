using System.Globalization;

namespace ShadowBackup.App.Shell;

/// <summary>
/// The languages the app is translated into, and the user's choice among them (<see cref="AppSettings.Language"/>;
/// <see langword="null"/> follows Windows). The choice applies when the app starts, before any window or text is made:
/// resources load in that language, while dates, times and numbers keep following the user's regional format.
/// </summary>
public static class AppLanguage
{
    public const string English = "en-US";

    public const string Turkish = "tr-TR";

    /// <summary><paramref name="language"/> when the app has it; <see langword="null"/> (follow Windows) otherwise.</summary>
    public static string? Supported(string? language) => language is English or Turkish ? language : null;

    /// <summary>
    /// Makes <paramref name="language"/>, when supported, the UI culture of every thread; with none chosen, Windows'
    /// display language stays.
    /// </summary>
    public static void ApplyUiCulture(string? language)
    {
        if (Supported(language) is { } chosen)
        {
            var culture = CultureInfo.GetCultureInfo(chosen);
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }
    }
}
