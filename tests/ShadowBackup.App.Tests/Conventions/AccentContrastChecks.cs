using System.Globalization;

namespace ShadowBackup.App.Tests.Conventions;

/// <summary>
/// The accent has to read: in the Light and Dark themes, the text on the accent (primary buttons) and the accent on
/// the surfaces it sits on (accent text, progress bars, selection marks on cards and on the canvas) must reach the
/// WCAG 4.5:1 contrast ratio. High contrast uses the system's colours and is not checked.
/// </summary>
internal static class AccentContrastChecks
{
    private const double MinimumRatio = 4.5;

    private static readonly string[] Themes = ["Light", "Dark"];

    private static readonly (string Foreground, string Background)[] Pairs =
    [
        ("AppTextOnAccentBrush", "AppAccentBrush"),
        ("AppAccentBrush", "AppCardBrush"),
        ("AppAccentBrush", "AppCanvasBrush"),
    ];

    /// <summary>
    /// The accent pairs of <paramref name="themeXaml"/> below 4.5:1, as
    /// "AppTextOnAccentBrush (#FFFFFF) on AppAccentBrush (#A3A6FF) in Dark is 2.22:1".
    /// </summary>
    public static IReadOnlyList<string> ContrastShortfalls(string themeXaml)
    {
        var themes = ThemeColours.ThemeDictionaries(themeXaml);
        var shortfalls = new List<string>();
        foreach (var theme in Themes)
        {
            var dictionary = themes.GetValueOrDefault(theme);
            foreach (var (foreground, background) in Pairs)
            {
                if (ThemeColours.BrushColour(dictionary, foreground) is not { } fore
                    || ThemeColours.BrushColour(dictionary, background) is not { } back)
                {
                    shortfalls.Add($"{foreground} on {background} in {theme}: a brush is missing");
                    continue;
                }

                var ratio = ContrastRatio(fore, back);
                if (ratio < MinimumRatio)
                {
                    shortfalls.Add(string.Create(CultureInfo.InvariantCulture, $"{foreground} (#{fore:X6}) on {background} (#{back:X6}) in {theme} is {ratio:0.00}:1"));
                }
            }
        }

        return shortfalls;
    }

    /// <summary>The WCAG 2 contrast ratio of two 0xRRGGBB colours.</summary>
    private static double ContrastRatio(uint first, uint second)
    {
        var (a, b) = (RelativeLuminance(first), RelativeLuminance(second));
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double RelativeLuminance(uint colour) =>
        (0.2126 * Linear((colour >> 16) & 0xFF)) + (0.7152 * Linear((colour >> 8) & 0xFF)) + (0.0722 * Linear(colour & 0xFF));

    private static double Linear(uint channel)
    {
        var value = channel / 255.0;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }
}
