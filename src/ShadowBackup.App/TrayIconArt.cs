using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>
/// The tray icon's pictures, drawn at any size instead of shipped as files: the app's logo (two offset rounded squares in
/// the accent colour), plain for "protected", dimmed to the pending colour while the status is not known yet, and
/// otherwise with a badge at the bottom right in the status colour, cut out of the logo by a transparent ring so it reads
/// on any taskbar. Light and dark taskbars get their own colours (the design's light and dark tokens: accent, warning,
/// error, pending). The colours are those of Themes/Theme.xaml's AppAccentBrush, AppPendingBrush, AppWarningBrush and
/// AppErrorBrush; a convention test keeps them equal.
/// </summary>
internal static class TrayIconArt
{
    // The design's colours (Themes/Theme.xaml), light taskbar / dark taskbar, as 0xRRGGBB.
    private const uint AccentLight = 0x4547C2;
    private const uint AccentDark = 0xA3A6FF;
    private const uint PendingLight = 0x8A939C;
    private const uint PendingDark = 0x9AA3AD;
    private const uint WarningLight = 0x9D5D00;
    private const uint WarningDark = 0xE3A646;
    private const uint ErrorLight = 0xC42B1C;
    private const uint ErrorDark = 0xFF99A4;

    // Geometry on a 16-unit grid, scaled to the icon's size.
    private const double Grid = 16;
    private const double SquareHalf = 4.25;
    private const double SquareRadius = 2;
    private const double Stroke = 1.5;
    private const double BackCenter = 6;
    private const double FrontCenter = 10;
    private const double BadgeCenter = 12.25;
    private const double BadgeRadius = 3.5;
    private const double BadgeRing = 1.25;
    private const int Samples = 4;

    /// <summary>The badge colour of <paramref name="badge"/> as 0xRRGGBB; <see langword="null"/> for no badge.</summary>
    public static uint? BadgeColor(TrayBadge badge, bool lightTaskbar) => badge switch
    {
        TrayBadge.Running => lightTaskbar ? AccentLight : AccentDark,
        TrayBadge.Paused => lightTaskbar ? PendingLight : PendingDark,
        TrayBadge.NeedsAttention => lightTaskbar ? WarningLight : WarningDark,
        TrayBadge.Failed => lightTaskbar ? ErrorLight : ErrorDark,
        _ => null,
    };

    /// <summary>The logo's colour as 0xRRGGBB: the accent (AppAccentBrush) in every known state, protected included, or the pending colour while the status is not known.</summary>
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
        var logo = LogoColor(badge, lightTaskbar);
        var badgeColor = BadgeColor(badge, lightTaskbar);
        var scale = Grid / size;
        var pixels = new uint[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                int logoHits = 0, badgeHits = 0;
                for (var sy = 0; sy < Samples; sy++)
                {
                    for (var sx = 0; sx < Samples; sx++)
                    {
                        var px = (x + ((sx + 0.5) / Samples)) * scale;
                        var py = (y + ((sy + 0.5) / Samples)) * scale;
                        switch (Layer(px, py, badgeColor is not null))
                        {
                            case 1:
                                logoHits++;
                                break;
                            case 2:
                                badgeHits++;
                                break;
                            default:
                                break;
                        }
                    }
                }

                var hits = logoHits + badgeHits;
                if (hits == 0)
                {
                    continue;
                }

                var r = Mix(logo >> 16, (badgeColor ?? 0) >> 16);
                var g = Mix(logo >> 8, (badgeColor ?? 0) >> 8);
                var b = Mix(logo, badgeColor ?? 0);
                var a = (uint)Math.Round(255.0 * hits / (Samples * Samples));
                pixels[(y * size) + x] = (a << 24) | (r << 16) | (g << 8) | b;

                uint Mix(uint logoChannel, uint badgeChannel) =>
                    (uint)Math.Round((((double)(logoChannel & 0xFF) * logoHits) + ((double)(badgeChannel & 0xFF) * badgeHits)) / hits);
            }
        }

        return pixels;
    }

    /// <summary>What covers a point of the 16-unit grid: 0 nothing, 1 the logo, 2 the badge.</summary>
    private static int Layer(double x, double y, bool badged)
    {
        if (badged)
        {
            var distance = Math.Sqrt(((x - BadgeCenter) * (x - BadgeCenter)) + ((y - BadgeCenter) * (y - BadgeCenter)));
            if (distance <= BadgeRadius)
            {
                return 2;
            }

            if (distance <= BadgeRadius + BadgeRing)
            {
                return 0;
            }
        }

        var front = RoundedSquare(x - FrontCenter, y - FrontCenter);
        if (Math.Abs(front) <= Stroke / 2)
        {
            return 1;
        }

        // The back square shows only outside the front one, so the front one lies on top.
        return front > Stroke / 2 && Math.Abs(RoundedSquare(x - BackCenter, y - BackCenter)) <= Stroke / 2 ? 1 : 0;
    }

    /// <summary>The signed distance from a point (relative to the centre) to the outline of the logo's rounded square.</summary>
    private static double RoundedSquare(double x, double y)
    {
        var qx = Math.Abs(x) - (SquareHalf - SquareRadius);
        var qy = Math.Abs(y) - (SquareHalf - SquareRadius);
        var outside = Math.Sqrt((Math.Max(qx, 0) * Math.Max(qx, 0)) + (Math.Max(qy, 0) * Math.Max(qy, 0)));
        return outside + Math.Min(Math.Max(qx, qy), 0) - SquareRadius;
    }
}
