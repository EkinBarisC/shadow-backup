using System.Globalization;
using System.Text.RegularExpressions;

namespace ShadowBackup.App.Tests.Conventions;

/// <summary>
/// The tray icon is drawn at run time (<c>TrayIconArt.cs</c>), so its colours are written out in C#. They are the
/// theme's: <c>{Name}Light</c> and <c>{Name}Dark</c> must equal <c>App{Name}Brush</c> in the theme's Light and Dark
/// dictionaries.
/// </summary>
internal static partial class TrayArtChecks
{
    /// <summary>
    /// The colour constants of <paramref name="trayArtSource"/> that differ from (or have no) theme brush in
    /// <paramref name="themeXaml"/>, as "AccentLight = #4547C2: AppAccentBrush in Light is #4547C3".
    /// </summary>
    public static IReadOnlyList<string> ColourMismatches(string trayArtSource, string themeXaml)
    {
        var themes = ThemeColours.ThemeDictionaries(themeXaml);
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
            let themed = ThemeColours.BrushColour(themes.GetValueOrDefault(theme), brush)
            where themed != value
            select $"{name}{theme} = #{value:X6}: {brush} in {theme} is {(themed is { } c ? $"#{c:X6}" : "missing")}"];
    }

    [GeneratedRegex(@"const\s+uint\s+(?<name>[A-Z]\w*?)(?<theme>Light|Dark)\s*=\s*0x(?<value>[0-9A-Fa-f]{6})\s*;", RegexOptions.CultureInvariant)]
    private static partial Regex ColourConstant();
}
