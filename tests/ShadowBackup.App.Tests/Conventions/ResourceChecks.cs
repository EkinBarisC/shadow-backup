using System.Text.RegularExpressions;

namespace ShadowBackup.App.Tests.Conventions;

/// <summary>
/// Compares two languages' resources: every key in both, none empty, and each value with the same format placeholders
/// (<c>{0}</c>, <c>{1:N0}</c>...), so a translation can neither go missing nor drop or invent a value.
/// </summary>
internal static partial class ResourceChecks
{
    public static IReadOnlyList<string> Differences(IReadOnlyDictionary<string, string> english, IReadOnlyDictionary<string, string> translated)
    {
        var offences = new List<string>();
        offences.AddRange(english.Keys.Where(key => !translated.ContainsKey(key)).Select(key => $"{key}: only in English"));
        offences.AddRange(translated.Keys.Where(key => !english.ContainsKey(key)).Select(key => $"{key}: only in Turkish"));
        foreach (var (key, value) in english)
        {
            if (!translated.TryGetValue(key, out var translation))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(translation) && !string.IsNullOrWhiteSpace(value))
            {
                offences.Add($"{key}: empty in Turkish");
                continue;
            }

            var expected = Placeholders(value);
            var actual = Placeholders(translation);
            if (!expected.SequenceEqual(actual))
            {
                offences.Add($"{key}: placeholders {Describe(expected)} in English but {Describe(actual)} in Turkish");
            }
        }

        return offences;
    }

    private static List<string> Placeholders(string value) =>
        [.. Placeholder().Matches(value).Select(match => "{" + match.Groups[1].Value + "}").Distinct().Order(StringComparer.Ordinal)];

    private static string Describe(List<string> placeholders) => placeholders.Count == 0 ? "none" : string.Join(", ", placeholders);

    [GeneratedRegex(@"\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();
}
