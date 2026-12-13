using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ShadowBackup.App.Tests.Conventions;

/// <summary>
/// The tray icon is drawn at run time (<c>TrayIconArt.cs</c>), so its colours are written out in C#. They are the
/// theme's: <c>{Name}Light</c> and <c>{Name}Dark</c> must equal <c>App{Name}Brush</c> in the theme's Light and Dark
/// dictionaries.
/// </summary>
internal static partial class TrayArtChecks
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    /// <summary>
    /// The colour constants of <paramref name="trayArtSource"/> that differ from (or have no) theme brush in
    /// <paramref name="themeXaml"/>, as "AccentLight = #0B6E5E: AppAccentBrush in Light is #0B6E5F".
    /// </summary>
    public static IReadOnlyList<string> ColourMismatches(string trayArtSource, string themeXaml)
    {
        var themes = XDocument.Parse(themeXaml).Descendants()
            .Where(element => element.Name.LocalName == "ResourceDictionary.ThemeDictionaries")
            .SelectMany(dictionaries => dictionaries.Elements())
            .ToDictionary(theme => (string)theme.Attribute(Xaml + "Key")!, StringComparer.Ordinal);
        var colours = ColourConstant().Matches(trayArtSource).ToList();
        if (colours.Count == 0)
        {
            return ["no colour constants found: the check reads 'private const uint {Name}Light|Dark = 0xRRGGBB;'"];
        }

        return [.. from colour in colours
            let name = colour.Groups["name"].Value
            let theme = colour.Groups["theme"].Value
            let value = uint.Parse(colour.Groups["value"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            let brush = $"App{name}Brush"
            let themed = BrushColour(themes.GetValueOrDefault(theme), brush)
            where themed != value
            select $"{name}{theme} = #{value:X6}: {brush} in {theme} is {(themed is { } c ? $"#{c:X6}" : "missing")}"];
    }

    /// <summary>The 0xRRGGBB colour of the <c>SolidColorBrush</c> keyed <paramref name="key"/> in <paramref name="theme"/>.</summary>
    private static uint? BrushColour(XElement? theme, string key) =>
        theme?.Elements()
            .Where(entry => entry.Name.LocalName == "SolidColorBrush" && (string?)entry.Attribute(Xaml + "Key") == key)
            .Select(entry => (string?)entry.Attribute("Color"))
            .Where(colour => colour is { Length: 9 } && colour[0] == '#')
            .Select(colour => (uint?)(uint.Parse(colour![1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) & 0xFFFFFF))
            .FirstOrDefault();

    [GeneratedRegex(@"const\s+uint\s+(?<name>[A-Z]\w*?)(?<theme>Light|Dark)\s*=\s*0x(?<value>[0-9A-Fa-f]{6})\s*;", RegexOptions.CultureInvariant)]
    private static partial Regex ColourConstant();
}
