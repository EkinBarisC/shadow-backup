using System.Globalization;
using System.Xml.Linq;

namespace ShadowBackup.App.Tests.Conventions;

/// <summary>
/// The colours the theme file writes out, read the way the convention checks need them: the brushes of each theme
/// dictionary (Light, Dark, HighContrast), by key, as 0xRRGGBB.
/// </summary>
internal static class ThemeColours
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    /// <summary>The theme dictionaries of <paramref name="themeXaml"/>, by their <c>x:Key</c>.</summary>
    public static IReadOnlyDictionary<string, XElement> ThemeDictionaries(string themeXaml) =>
        XDocument.Parse(themeXaml).Descendants()
            .Where(element => element.Name.LocalName == "ResourceDictionary.ThemeDictionaries")
            .SelectMany(dictionaries => dictionaries.Elements())
            .ToDictionary(theme => (string)theme.Attribute(Xaml + "Key")!, StringComparer.Ordinal);

    /// <summary>The 0xRRGGBB colour of the <c>SolidColorBrush</c> keyed <paramref name="key"/> in <paramref name="theme"/>.</summary>
    public static uint? BrushColour(XElement? theme, string key) =>
        theme?.Elements()
            .Where(entry => entry.Name.LocalName == "SolidColorBrush" && (string?)entry.Attribute(Xaml + "Key") == key)
            .Select(entry => (string?)entry.Attribute("Color"))
            .Where(colour => colour is { Length: 9 } && colour[0] == '#')
            .Select(colour => (uint?)(uint.Parse(colour![1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) & 0xFFFFFF))
            .FirstOrDefault();
}
