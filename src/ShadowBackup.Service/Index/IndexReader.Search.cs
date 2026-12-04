using System.Text.Json;

namespace ShadowBackup.Service.Index;

/// <summary>Where a cached entry appears: one path of one cached snapshot.</summary>
/// <param name="RepositoryId">The snapshot's repository.</param>
/// <param name="SnapshotId">The snapshot's full ID.</param>
/// <param name="Path">The entry's path inside the snapshot ('\' separated).</param>
/// <param name="Type">File, folder or link.</param>
/// <param name="Size">A file's size.</param>
/// <param name="Mtime">The last-write time, if stored.</param>
internal sealed record CachedOccurrence(Guid RepositoryId, string SnapshotId, string Path, TreeEntryType Type, long? Size, DateTimeOffset? Mtime);

/// <summary>The search queries of the Index cache (<c>Snapshots.Search</c>).</summary>
internal sealed partial class IndexReader
{
    /// <summary>
    /// The distinct cached names that match <paramref name="pattern"/>: the trigram index narrows them down when the
    /// pattern has a long enough literal run, and each candidate is checked against the pattern itself.
    /// </summary>
    public IEnumerable<string> MatchingNames(NamePattern pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        using var command = Connection.CreateCommand();
        if (pattern.CandidateQuery is { } query)
        {
            command.CommandText = "SELECT n.Name, n.Folded FROM NameSearch JOIN Names n ON n.Id = NameSearch.rowid WHERE NameSearch MATCH $query";
            command.Parameters.AddWithValue("$query", query);
        }
        else
        {
            command.CommandText = "SELECT Name, Folded FROM Names";
        }

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (pattern.MatchesFolded(reader.GetString(1)))
            {
                yield return reader.GetString(0);
            }
        }
    }

    /// <summary>
    /// Every path of every cached snapshot whose last segment is one of <paramref name="names"/> (exactly), optionally of
    /// one <paramref name="type"/>: each entry's path is rebuilt upwards, from its folder to every folder that holds that
    /// folder, up to the snapshots whose root it reaches.
    /// </summary>
    public List<CachedOccurrence> Occurrences(IReadOnlyCollection<string> names, TreeEntryType? type)
    {
        ArgumentNullException.ThrowIfNull(names);
        using var command = Connection.CreateCommand();
        command.CommandText =
            $"""
            WITH RECURSIVE Up(TreeId, Path, Type, Size, Mtime) AS (
                SELECT e.TreeId, e.Name, e.Type, e.Size, e.Mtime FROM Entries e INDEXED BY IX_Entries_Name
                WHERE e.Name IN (SELECT value FROM json_each($names)){(type is null ? "" : " AND e.Type = $type")}
                UNION ALL
                SELECT p.TreeId, p.Name || '\' || u.Path, u.Type, u.Size, u.Mtime FROM Up u JOIN Entries p ON p.SubtreeId = u.TreeId
            )
            SELECT s.RepositoryId, s.SnapshotId, u.Path, u.Type, u.Size, u.Mtime FROM Up u JOIN Snapshots s ON s.RootTreeId = u.TreeId
            """;
        command.Parameters.AddWithValue("$names", JsonSerializer.Serialize(names));
        if (type is { } only)
        {
            command.Parameters.AddWithValue("$type", IndexStore.TypeNumber(only));
        }

        using var reader = command.ExecuteReader();
        var occurrences = new List<CachedOccurrence>();
        while (reader.Read())
        {
            occurrences.Add(new CachedOccurrence(
                Guid.Parse(reader.GetString(0)),
                reader.GetString(1),
                reader.GetString(2),
                IndexStore.TypeOf(reader.GetInt32(3)),
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                reader.IsDBNull(5) ? null : new DateTimeOffset(reader.GetInt64(5), TimeSpan.Zero)));
        }

        return occurrences;
    }
}
