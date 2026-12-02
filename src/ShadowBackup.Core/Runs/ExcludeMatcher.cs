using System.Text;
using System.Text.RegularExpressions;

namespace ShadowBackup.Runs;

/// <summary>
/// Exclude patterns (CONTEXT.md "Exclude"), matched case-insensitively against the full path of each entry.
/// <c>*</c> matches within one path segment, <c>?</c> one character, and <c>**</c> any number of whole segments.
/// <c>/</c> and <c>\</c> are equivalent. A pattern that is not rooted (no drive or leading separator) matches at any depth,
/// as if it started with <c>**\</c>: <c>*.log</c> excludes every log file, <c>node_modules</c> every such folder.
/// An excluded folder is skipped with everything inside it.
/// </summary>
internal sealed class ExcludeMatcher
{
    private readonly Regex[] _patterns;

    public ExcludeMatcher(IEnumerable<string> patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        _patterns = [.. patterns.Select(Compile)];
    }

    public bool IsExcluded(string fullPath) =>
        _patterns.Length > 0 && _patterns.Any(pattern => pattern.IsMatch(fullPath.Replace('/', '\\')));

    private static Regex Compile(string pattern)
    {
        var normalized = pattern.Replace('/', '\\').TrimEnd('\\');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException($"The exclude pattern '{pattern}' is empty.", nameof(pattern));
        }

        var rooted = Path.IsPathRooted(normalized) || normalized.StartsWith("**", StringComparison.Ordinal);
        var regex = new StringBuilder(rooted ? "^" : @"^(?:.*\\)?");
        for (var i = 0; i < normalized.Length; i++)
        {
            var c = normalized[i];
            if (c == '*' && i + 1 < normalized.Length && normalized[i + 1] == '*')
            {
                var followedBySeparator = i + 2 < normalized.Length && normalized[i + 2] == '\\';
                regex.Append(followedBySeparator ? @"(?:.*\\)?" : ".*");
                i += followedBySeparator ? 2 : 1;
            }
            else
            {
                regex.Append(c switch
                {
                    '*' => @"[^\\]*",
                    '?' => @"[^\\]",
                    _ => Regex.Escape(c.ToString()),
                });
            }
        }

        regex.Append('$');
        return new Regex(regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
}
