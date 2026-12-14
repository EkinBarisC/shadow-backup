using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests;

/// <summary>
/// The tray icon's pixels, through the render call the tray uses: the Eclipse (an accent light up-left behind a dark disk)
/// with the status badge at the bottom right. Points are named on the art's 16-unit grid and sampled in the pixel that
/// holds them, at 16 and 32 px on light and dark taskbars.
/// </summary>
public sealed class TrayIconArtTests
{
    private const uint Transparent = 0;

    /// <summary>Every taskbar (light or not) and size the tests draw at.</summary>
    private static readonly (bool Light, int Size)[] TaskbarSizes = [(true, 16), (true, 32), (false, 16), (false, 32)];

    /// <summary>Every taskbar and size the tests draw at.</summary>
    public static TheoryData<bool, int> Taskbars
    {
        get
        {
            var data = new TheoryData<bool, int>();
            foreach (var (light, size) in TaskbarSizes)
            {
                data.Add(light, size);
            }

            return data;
        }
    }

    /// <summary>Every badge, at every taskbar and size.</summary>
    public static TheoryData<TrayBadge, bool, int> Badges
    {
        get
        {
            var data = new TheoryData<TrayBadge, bool, int>();
            foreach (var badge in Enum.GetValues<TrayBadge>())
            {
                foreach (var (light, size) in TaskbarSizes)
                {
                    data.Add(badge, light, size);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Badges))]
    public void The_disks_centre_is_the_disk_colour_fully_opaque(TrayBadge badge, bool lightTaskbar, int size)
    {
        var pixels = TrayIconArt.Render(badge, lightTaskbar, size);

        // Not the disk's exact centre (8.5, 8.5): at 16 px that pixel spans (8, 8)-(9, 9), and with a badge its lower-right
        // corner falls in the badge's transparent ring, so it is not fully opaque. The pixel up-left of it is all disk.
        Assert.Equal(Opaque(Disk(lightTaskbar)), At(pixels, size, 7.9, 7.9));
    }

    [Theory]
    [MemberData(nameof(Badges))]
    public void The_upper_left_crescent_is_the_accent_or_pending_while_the_status_is_unknown(TrayBadge badge, bool lightTaskbar, int size)
    {
        var pixels = TrayIconArt.Render(badge, lightTaskbar, size);
        var light = badge == TrayBadge.Unknown ? Pending(lightTaskbar) : Accent(lightTaskbar);

        // Inside the light, outside the disk: on both sides of the crescent.
        Assert.Equal(Opaque(light), At(pixels, size, 2.5, 5.5));
        Assert.Equal(Opaque(light), At(pixels, size, 5.5, 2.5));
    }

    [Theory]
    [MemberData(nameof(Badges))]
    public void The_lower_right_corner_beyond_both_circles_is_transparent(TrayBadge badge, bool lightTaskbar, int size)
    {
        var pixels = TrayIconArt.Render(badge, lightTaskbar, size);

        Assert.Equal(Transparent, At(pixels, size, 15.9, 15.9));
    }

    [Theory]
    [MemberData(nameof(Badges))]
    public void A_badge_is_its_status_colour_inside_a_transparent_ring(TrayBadge badge, bool lightTaskbar, int size)
    {
        if (BadgeColour(badge, lightTaskbar) is not { } colour)
        {
            return;
        }

        var pixels = TrayIconArt.Render(badge, lightTaskbar, size);

        Assert.Equal(Opaque(colour), At(pixels, size, 12.25, 12.25));
        // On the ring, where the disk would otherwise show.
        Assert.Equal(Transparent, At(pixels, size, 10.5, 8.5));
    }

    [Theory]
    [MemberData(nameof(Taskbars))]
    public void Protected_puts_no_badge_colour_in_the_bottom_right(bool lightTaskbar, int size)
    {
        var pixels = TrayIconArt.Render(TrayBadge.None, lightTaskbar, size);
        var badgeColours = Enum.GetValues<TrayBadge>().Select(badge => BadgeColour(badge, lightTaskbar)).OfType<uint>().ToHashSet();

        var badged = PixelsWhere(size, (x, y) => Distance(x, y, 12.25, 12.25) <= 3.5)
            .Where(pixel => badgeColours.Contains(pixels[pixel] & 0xFFFFFF))
            .ToList();

        Assert.Empty(badged);
        // The disk shows there instead (on its anti-aliased edge at 16 px).
        Assert.Equal(Disk(lightTaskbar), At(pixels, size, 12.25, 12.25) & 0xFFFFFF);
    }

    [Theory]
    [MemberData(nameof(Badges))]
    public void A_badge_never_covers_the_upper_left_crescent(TrayBadge badge, bool lightTaskbar, int size)
    {
        var pixels = TrayIconArt.Render(badge, lightTaskbar, size);
        var plain = TrayIconArt.Render(badge == TrayBadge.Unknown ? TrayBadge.Unknown : TrayBadge.None, lightTaskbar, size);
        var badgeColour = BadgeColour(badge, lightTaskbar);

        // Every pixel whose centre is inside the light and outside the disk.
        var crescent = PixelsWhere(size, (x, y) => Distance(x, y, 7, 7) <= 5.75 && Distance(x, y, 8.5, 8.5) > 5.75).ToList();

        Assert.NotEmpty(crescent);
        Assert.All(crescent, pixel => Assert.Equal(plain[pixel], pixels[pixel]));
        if (badgeColour is { } colour && colour != Accent(lightTaskbar))
        {
            Assert.DoesNotContain(crescent, pixel => (pixels[pixel] & 0xFFFFFF) == colour);
        }
    }

    /// <summary>The design's colours (Themes/Theme.xaml) on a light or dark taskbar, as 0xRRGGBB.</summary>
    private static uint Accent(bool lightTaskbar) => lightTaskbar ? 0x4547C2u : 0xA3A6FFu;

    private static uint Disk(bool lightTaskbar) => lightTaskbar ? 0x1C1D2Bu : 0x34365Au;

    private static uint Pending(bool lightTaskbar) => lightTaskbar ? 0x8A939Cu : 0x9AA3ADu;

    private static uint? BadgeColour(TrayBadge badge, bool lightTaskbar) => badge switch
    {
        TrayBadge.Running => Accent(lightTaskbar),
        TrayBadge.Paused => Pending(lightTaskbar),
        TrayBadge.NeedsAttention => lightTaskbar ? 0x9D5D00u : 0xE3A646u,
        TrayBadge.Failed => lightTaskbar ? 0xC42B1Cu : 0xFF99A4u,
        _ => null,
    };

    /// <summary>The indexes of the pixels whose centres, on the 16-unit grid, satisfy <paramref name="inside"/>.</summary>
    private static IEnumerable<int> PixelsWhere(int size, Func<double, double, bool> inside) =>
        from row in Enumerable.Range(0, size)
        from column in Enumerable.Range(0, size)
        where inside((column + 0.5) * 16 / size, (row + 0.5) * 16 / size)
        select (row * size) + column;

    private static double Distance(double x, double y, double cx, double cy) => Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)));

    /// <summary>The pixel of a <paramref name="size"/>-pixel icon that holds the grid point (<paramref name="x"/>, <paramref name="y"/>).</summary>
    private static uint At(uint[] pixels, int size, double x, double y)
    {
        var column = (int)(x * size / 16);
        var row = (int)(y * size / 16);
        return pixels[(row * size) + column];
    }

    private static uint Opaque(uint rgb) => 0xFF000000 | rgb;
}
