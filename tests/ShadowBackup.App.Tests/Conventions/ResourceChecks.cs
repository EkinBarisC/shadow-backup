using System.Text.RegularExpressions;

namespace ShadowBackup.App.Tests.Conventions;

/// <summary>
/// Compares two languages' resources: every key in both, none empty, and each value with the same format placeholders
/// (<c>{0}</c>, <c>{1:N0}</c>...), the same number of line breaks and the same paths and patterns, so a translation can
/// neither go missing, drop or invent a value, nor lose a backslash to an escape (the <c>\n</c> of <c>\\nas</c> read as a newline).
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

            if (LineBreaks(translation) != LineBreaks(value))
            {
                offences.Add($"{key}: {LineBreaks(value)} line breaks in English but {LineBreaks(translation)} in Turkish");
            }

            var englishLiterals = Literals(value);
            var turkishLiterals = Literals(translation);
            if (!englishLiterals.SequenceEqual(turkishLiterals))
            {
                offences.Add($"{key}: paths and patterns {Describe(englishLiterals)} in English but {Describe(turkishLiterals)} in Turkish");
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

    /// <summary>
    /// The keys whose text asks the user a question (ends with "?"): the UI states what will happen and names the action
    /// on its buttons instead. A "?" inside a sentence (a wildcard) passes.
    /// </summary>
    public static IReadOnlyList<string> Questions(IReadOnlyDictionary<string, string> resources) =>
        [.. resources.Where(entry => entry.Value.TrimEnd().EndsWith('?')).Select(entry => entry.Key)];

    private static List<string> Placeholders(string value) =>
        [.. Placeholder().Matches(value).Select(match => "{" + match.Groups[1].Value + "}").Distinct().Order(StringComparer.Ordinal)];

    private static int LineBreaks(string value) => value.Count(character => character == '\n');

    /// <summary>
    /// What a translation copies as it is: every word with a backslash (a path such as <c>\\nas\backups\pc</c>, a
    /// pattern such as <c>**\node_modules</c>), so a lost or doubled backslash, or one read as an escape, shows.
    /// </summary>
    private static List<string> Literals(string value) =>
        [.. Literal().Matches(value).Select(match => match.Value.TrimEnd('.', ':', '!', '?')).Order(StringComparer.Ordinal)];

    private static string Describe(List<string> placeholders) => placeholders.Count == 0 ? "none" : string.Join(", ", placeholders);

    [GeneratedRegex(@"[^\s""'“”«»(),;]*\\[^\s""'“”«»(),;]*")]
    private static partial Regex Literal();

    [GeneratedRegex(@"\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();
}
