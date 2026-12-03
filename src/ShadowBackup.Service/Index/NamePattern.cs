using System.Text;
using System.Text.RegularExpressions;

namespace ShadowBackup.Service.Index;

/// <summary>
/// What <c>Snapshots.Search</c> looks for in entry names: a substring, or with <c>*</c> (any run of characters) or
/// <c>?</c> (one character) a pattern the whole name must match. Both compare folded names (<see cref="Fold"/>), so a
/// search ignores case, and the Turkish dotted and dotless i in either case are one letter: "istanbul" finds
/// "İSTANBUL.docx" and "Istanbul.docx" whatever the language of the person searching or of the one who named the file.
/// </summary>
internal sealed class NamePattern
{
    private readonly string _folded;
    private readonly Regex? _wildcard;

    private NamePattern(string folded, Regex? wildcard)
    {
        _folded = folded;
        _wildcard = wildcard;
    }

    /// <summary>
    /// The FTS5 query (over the trigram index of folded names) that every matching name satisfies: each literal run of
    /// three or more characters as a phrase; <see langword="null"/> when no run is that long, and every name is a candidate.
    /// </summary>
    public string? CandidateQuery { get; private init; }

    /// <summary>Parses <paramref name="pattern"/>.</summary>
    /// <exception cref="ArgumentException">The pattern is empty.</exception>
    public static NamePattern Parse(string pattern)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        var folded = Fold(pattern);
        var wildcard = folded.AsSpan().IndexOfAny('*', '?') >= 0;
        Regex? regex = null;
        if (wildcard)
        {
            var expression = new StringBuilder("^");
            foreach (var c in folded)
            {
                expression.Append(c switch
                {
                    '*' => ".*",
                    '?' => ".",
                    _ => Regex.Escape(c.ToString()),
                });
            }

            regex = new Regex(expression.Append('$').ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline);
        }

        var runs = folded.Split(['*', '?'], StringSplitOptions.RemoveEmptyEntries)
            .Where(run => run.EnumerateRunes().Count() >= 3)
            .Select(run => "\"" + run.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"")
            .ToList();
        return new NamePattern(folded, regex) { CandidateQuery = runs.Count > 0 ? string.Join(" AND ", runs) : null };
    }

    /// <summary>
    /// A name as search compares it: each character lower-cased by the invariant rules, except that I, İ and ı all
    /// become i (Turkish lower-cases I to ı and İ to i; the invariant rules leave ı alone). One character for one, so
    /// a folded name is as long as the name.
    /// </summary>
    public static string Fold(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return string.Create(name.Length, name, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = source[i] switch
                {
                    'I' or 'İ' or 'ı' => 'i',
                    var c => char.ToLowerInvariant(c),
                };
            }
        });
    }

    /// <summary>Whether a name whose folded form is <paramref name="foldedName"/> matches.</summary>
    public bool MatchesFolded(string foldedName) =>
        _wildcard?.IsMatch(foldedName) ?? foldedName.Contains(_folded, StringComparison.Ordinal);

    /// <summary>Whether <paramref name="name"/> matches.</summary>
    public bool Matches(string name) => MatchesFolded(Fold(name));
}
