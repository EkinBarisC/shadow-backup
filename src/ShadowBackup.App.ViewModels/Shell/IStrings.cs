using System.Globalization;

namespace ShadowBackup.App.Shell;

/// <summary>
/// The app's user-visible text, by resource key. The app reads its <c>.resw</c> resources through the Windows App SDK
/// resource loader, in the user's language; ViewModels never hold user-visible literals (a static test enforces it).
/// </summary>
public interface IStrings
{
    /// <summary>The text of resource <paramref name="key"/>.</summary>
    string Text(string key);
}

public static class StringsExtensions
{
    /// <summary>The text of resource <paramref name="key"/>, a composite format, filled with <paramref name="args"/>.</summary>
    public static string Format(this IStrings strings, string key, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(strings);
        return string.Format(CultureInfo.CurrentCulture, strings.Text(key), args);
    }
}
