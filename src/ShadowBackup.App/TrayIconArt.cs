using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>
/// The tray icon's pictures, drawn at any size instead of shipped as files: the app's logo, the Eclipse (a light circle in
/// the accent color behind and up-left of a dark disk circle, so a lit crescent shows at the upper left), plain for
/// "protected", with its light dimmed to the pending color while the status is not known yet, and otherwise with a badge
/// at the bottom right in the status color, cut out of the logo by a transparent ring so it reads on any taskbar. Light
/// and dark taskbars get their own colors (the design's light and dark tokens: accent, logo disk, warning, error,
/// pending). The colors are those of Themes/Theme.xaml's AppAccentBrush, AppLogoDiskBrush, AppPendingBrush,
/// AppWarningBrush and AppErrorBrush; a convention test keeps them equal.
/// </summary>
internal static class TrayIconArt
{
    // The design's colors (Themes/Theme.xaml), light taskbar / dark taskbar, as 0xRRGGBB.
    private const uint AccentLight = 0x4547C2;
    private const uint AccentDark = 0xA3A6FF;
    private const uint LogoDiskLight = 0x1C1D2B;
    private const uint LogoDiskDark = 0x34365A;
    private const uint PendingLight = 0x8A939C;
    private const uint PendingDark = 0x9AA3AD;
    private const uint WarningLight = 0x9D5D00;
    private const uint WarningDark = 0xE3A646;
    private const uint ErrorLight = 0xC42B1C;
    private const uint ErrorDark = 0xFF99A4;

    // Geometry on a 16-unit grid, scaled to the icon's size.
    private const double Grid = 16;
    private const double LightCenter = 7;
    private const double DiskCenter = 8.5;
    private const double CircleRadius = 5.75;
    private const double BadgeCenter = 12.25;
    private const double BadgeRadius = 3.5;
    private const double BadgeRing = 1.25;
    private const int Samples = 4;

    /// <summary>What covers a point of the grid, from the back: the light, the disk on top of it, and the badge on top of both.</summary>
    private enum Layer
    {
        Nothing,
        Light,
        Disk,
        Badge,
    }

    /// <summary>The badge color of <paramref name="badge"/> as 0xRRGGBB; <see langword="null"/> for no badge.</summary>
    public static uint? BadgeColor(TrayBadge badge, bool lightTaskbar) => badge switch
    {
        TrayBadge.Running => lightTaskbar ? AccentLight : AccentDark,
        TrayBadge.Paused => lightTaskbar ? PendingLight : PendingDark,
        TrayBadge.NeedsAttention => lightTaskbar ? WarningLight : WarningDark,
        TrayBadge.Failed => lightTaskbar ? ErrorLight : ErrorDark,
        _ => null,
    };

    /// <summary>
    /// The color of the logo's light as 0xRRGGBB: the accent (AppAccentBrush) in every known state, protected included, or
    /// the pending color while the status is not known. The disk in front of it keeps its color in every state.
    /// </summary>
    public static uint LogoColor(TrayBadge badge, bool lightTaskbar) => badge == TrayBadge.Unknown
        ? lightTaskbar ? PendingLight : PendingDark
        : lightTaskbar ? AccentLight : AccentDark;

    /// <summary>
    /// The icon marked with <paramref name="badge"/> as <paramref name="size"/> x <paramref name="size"/> pixels, top-down rows,
    /// each 0xAARRGGBB with straight (not premultiplied) alpha, as a 32-bit icon image holds them.
    /// </summary>
    public static uint[] Render(TrayBadge badge, bool lightTaskbar, int size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        var badgeColor = BadgeColor(badge, lightTaskbar);
        ReadOnlySpan<uint> colors = [0, LogoColor(badge, lightTaskbar), lightTaskbar ? LogoDiskLight : LogoDiskDark, badgeColor ?? 0];
        var scale = Grid / size;
        var pixels = new uint[size * size];
        Span<int> layerHits = stackalloc int[4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                layerHits.Clear();
                for (var sy = 0; sy < Samples; sy++)
                {
                    for (var sx = 0; sx < Samples; sx++)
                    {
                        var px = (x + ((sx + 0.5) / Samples)) * scale;
                        var py = (y + ((sy + 0.5) / Samples)) * scale;
                        layerHits[(int)TopLayerAt(px, py, badgeColor is not null)]++;
                    }
                }

                var hits = (Samples * Samples) - layerHits[(int)Layer.Nothing];
                if (hits == 0)
                {
                    continue;
                }

                // Each channel is the layers' colors weighted by their hits, blended in floating point.
                double r = 0, g = 0, b = 0;
                for (var layer = (int)Layer.Light; layer <= (int)Layer.Badge; layer++)
                {
                    r += (double)((colors[layer] >> 16) & 0xFF) * layerHits[layer];
                    g += (double)((colors[layer] >> 8) & 0xFF) * layerHits[layer];
                    b += (double)(colors[layer] & 0xFF) * layerHits[layer];
                }

                var a = (uint)Math.Round(255.0 * hits / (Samples * Samples));
                pixels[(y * size) + x] = (a << 24) | ((uint)Math.Round(r / hits) << 16) | ((uint)Math.Round(g / hits) << 8) | (uint)Math.Round(b / hits);
            }
        }

        return pixels;
    }

    /// <summary>The top layer at a point of the 16-unit grid: what shows there.</summary>
    private static Layer TopLayerAt(double x, double y, bool badged)
    {
        if (badged)
        {
            var distance = Distance(x, y, BadgeCenter);
            if (distance <= BadgeRadius)
            {
                return Layer.Badge;
            }

            if (distance <= BadgeRadius + BadgeRing)
            {
                return Layer.Nothing;
            }
        }

        // The disk lies on top of the light, so the light shows only as a crescent at the upper left.
        return Distance(x, y, DiskCenter) <= CircleRadius ? Layer.Disk
            : Distance(x, y, LightCenter) <= CircleRadius ? Layer.Light
            : Layer.Nothing;
    }

    /// <summary>The distance from a point to (<paramref name="center"/>, <paramref name="center"/>).</summary>
    private static double Distance(double x, double y, double center) =>
        Math.Sqrt(((x - center) * (x - center)) + ((y - center) * (y - center)));
}
