using System.Buffers.Binary;

namespace ShadowBackup.App.Tests.Conventions;

/// <summary>
/// The app's <c>.ico</c> (Start menu, taskbar, Alt+Tab, Settings &gt; Apps, installer) must hold an image at every size
/// Windows asks for, each 32-bit so its edges blend into any background. The check reads the icon directory and each
/// image's own header (a PNG's or a DIB's), since the directory's bit count is only a hint.
/// </summary>
internal static class IconChecks
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// The sizes of <paramref name="sizes"/> that <paramref name="ico"/> lacks or holds at fewer than 32 bits, each as
    /// "<c>{size} px: {problem}</c>"; empty when every size is there in 32-bit.
    /// </summary>
    public static IReadOnlyList<string> MissingImages(byte[] ico, IReadOnlyList<int> sizes)
    {
        if (ico.Length < 6 || BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(2)) != 1)
        {
            return ["not an icon file"];
        }

        var images = new Dictionary<int, int>();
        var count = BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4));
        for (var index = 0; index < count; index++)
        {
            var entry = ico.AsSpan(6 + (16 * index), 16);
            int width = entry[0] == 0 ? 256 : entry[0];
            int height = entry[1] == 0 ? 256 : entry[1];
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            if (width == height)
            {
                images[width] = Math.Max(images.GetValueOrDefault(width), BitsPerPixel(ico.AsSpan(offset, length)));
            }
        }

        return sizes
            .Where(size => !images.TryGetValue(size, out var bits) || bits != 32)
            .Select(size => images.TryGetValue(size, out var bits) ? $"{size} px: {bits}-bit" : $"{size} px: missing")
            .ToList();
    }

    /// <summary>
    /// The bits per pixel of one image: a PNG's (32 for 8-bit RGBA) or a DIB's <c>biBitCount</c>.
    /// </summary>
    private static int BitsPerPixel(ReadOnlySpan<byte> image)
    {
        if (image.StartsWith(PngSignature))
        {
            // IHDR follows the signature: length, "IHDR", width, height, bit depth, colour type (6 = RGBA).
            var bitDepth = image[24];
            var colourType = image[25];
            var channels = colourType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
            return bitDepth * channels;
        }

        return BinaryPrimitives.ReadUInt16LittleEndian(image[14..]);
    }
}
