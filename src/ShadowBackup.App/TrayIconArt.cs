using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>
/// The tray icon's pictures, drawn at any size instead of shipped as files: the app's logo (two offset rounded squares in
/// the accent colour) and, for every status but "protected", a badge at the bottom right in the status colour, cut out of
/// the logo by a transparent ring so it reads on any taskbar. Light and dark taskbars get their own colours (the design's
/// light and dark tokens: accent, warning, error, pending).
/// </summary>
internal static class TrayIconArt
{
    // The design's colours (tokens.md), light taskbar / dark taskbar, as 0xRRGGBB.
    private const uint AccentLight = 0x0B6E5E;
    private const uint AccentDark = 0x4FC3A8;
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

    /// <summary>The badge colour of <paramref name="status"/> as 0xRRGGBB; <see langword="null"/> for no badge.</summary>
    public static uint? BadgeColor(TrayStatus status, bool lightTaskbar) => status switch
    {
        TrayStatus.Running => lightTaskbar ? AccentLight : AccentDark,
        TrayStatus.Paused => lightTaskbar ? PendingLight : PendingDark,
        TrayStatus.NeedsAttention => lightTaskbar ? WarningLight : WarningDark,
        TrayStatus.Failed => lightTaskbar ? ErrorLight : ErrorDark,
        _ => null,
    };

    /// <summary>
    /// The icon for <paramref name="status"/> as <paramref name="size"/> x <paramref name="size"/> pixels, top-down rows,
    /// each 0xAARRGGBB with straight (not premultiplied) alpha, as a 32-bit icon image holds them.
    /// </summary>
    public static uint[] Render(TrayStatus status, bool lightTaskbar, int size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        var logo = lightTaskbar ? AccentLight : AccentDark;
        var badge = BadgeColor(status, lightTaskbar);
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
                        switch (Layer(px, py, badge is not null))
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

                var r = Mix(logo >> 16, (badge ?? 0) >> 16);
                var g = Mix(logo >> 8, (badge ?? 0) >> 8);
                var b = Mix(logo, badge ?? 0);
                var a = (uint)Math.Round(255.0 * hits / (Samples * Samples));
                pixels[(y * size) + x] = (a << 24) | (r << 16) | (g << 8) | b;

                uint Mix(uint logoChannel, uint badgeChannel) =>
                    (uint)Math.Round((((logoChannel & 0xFF) * logoHits) + ((badgeChannel & 0xFF) * badgeHits)) / (double)hits);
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
