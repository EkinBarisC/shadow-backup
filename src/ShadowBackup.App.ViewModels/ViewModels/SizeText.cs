using ShadowBackup.App.Shell;

namespace ShadowBackup.App.ViewModels;

/// <summary>Byte counts as every screen shows them.</summary>
public static class SizeText
{
    /// <summary>A number of bytes in the largest unit that keeps it at least 1, in the user's culture ("9 bytes", "1.5 MB").</summary>
    public static string Of(IStrings strings, long bytes)
    {
        ArgumentNullException.ThrowIfNull(strings);
        double value = bytes;
        var unit = 0;
        while (Math.Abs(value) >= 1024 && unit < 4)
        {
            value /= 1024;
            unit++;
        }

        return unit switch
        {
            0 => strings.Format("Size_Bytes", bytes),
            1 => strings.Format("Size_KB", value),
            2 => strings.Format("Size_MB", value),
            3 => strings.Format("Size_GB", value),
            _ => strings.Format("Size_TB", value),
        };
    }
}
