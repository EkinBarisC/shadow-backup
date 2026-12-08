using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace ShadowBackup.Service.Updates;

/// <summary>
/// A SemVer 2.0 version ("1.2.3", "1.2.3-rc.1"; build metadata after '+' is ignored), ordered by SemVer precedence: a
/// pre-release comes before its release.
/// </summary>
internal sealed record SemanticVersion(int Major, int Minor, int Patch, string PreRelease) : IComparable<SemanticVersion>
{
    /// <summary>Whether it is a stable release (no pre-release suffix).</summary>
    public bool IsStable => PreRelease.Length == 0;

    /// <summary>Reads <paramref name="text"/> as a version ("v1.2.3" is accepted, as release tags are written).</summary>
    /// <returns>Whether it is one.</returns>
    public static bool TryParse(string? text, [NotNullWhen(true)] out SemanticVersion? version)
    {
        version = Parse(text);
        return version is not null;
    }

    private static SemanticVersion? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var value = text.Trim();
        if (value.StartsWith('v') || value.StartsWith('V'))
        {
            value = value[1..];
        }

        var plus = value.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            value = value[..plus];
        }

        var dash = value.IndexOf('-', StringComparison.Ordinal);
        var preRelease = dash < 0 ? string.Empty : value[(dash + 1)..];
        var core = (dash < 0 ? value : value[..dash]).Split('.');
        if (core.Length != 3 || (dash >= 0 && preRelease.Length == 0))
        {
            return null;
        }

        return TryNumber(core[0], out var major) && TryNumber(core[1], out var minor) && TryNumber(core[2], out var patch)
            ? new SemanticVersion(major, minor, patch, preRelease)
            : null;
    }

    public int CompareTo(SemanticVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var core = (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));
        if (core != 0)
        {
            return core;
        }

        return (IsStable, other.IsStable) switch
        {
            (true, true) => 0,
            (true, false) => 1,
            (false, true) => -1,
            _ => ComparePreRelease(PreRelease, other.PreRelease),
        };
    }

    public static bool operator <(SemanticVersion? left, SemanticVersion? right) => Comparer<SemanticVersion>.Default.Compare(left, right) < 0;

    public static bool operator >(SemanticVersion? left, SemanticVersion? right) => Comparer<SemanticVersion>.Default.Compare(left, right) > 0;

    public static bool operator <=(SemanticVersion? left, SemanticVersion? right) => Comparer<SemanticVersion>.Default.Compare(left, right) <= 0;

    public static bool operator >=(SemanticVersion? left, SemanticVersion? right) => Comparer<SemanticVersion>.Default.Compare(left, right) >= 0;

    public override string ToString() => IsStable
        ? string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}")
        : string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}-{PreRelease}");

    private static bool TryNumber(string text, out int value)
    {
        value = 0;
        return text.Length > 0 && text.All(char.IsAsciiDigit) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>SemVer's rule: identifier by identifier, numbers numerically and below text, a shorter list first.</summary>
    private static int ComparePreRelease(string left, string right)
    {
        var a = left.Split('.');
        var b = right.Split('.');
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var aNumeric = TryNumber(a[i], out var aNumber);
            var bNumeric = TryNumber(b[i], out var bNumber);
            var order = (aNumeric, bNumeric) switch
            {
                (true, true) => aNumber.CompareTo(bNumber),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(a[i], b[i]),
            };
            if (order != 0)
            {
                return order;
            }
        }

        return a.Length.CompareTo(b.Length);
    }
}
