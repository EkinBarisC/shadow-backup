using System.Runtime.CompilerServices;

namespace ShadowBackup.Service.Index;

/// <summary>
/// Finds the entries whose name matches a <see cref="NamePattern"/> across a set of snapshots, grouped by path: each
/// hit is one path of one repository with every snapshot that holds it there. The caller decides which snapshots are
/// searched (the repository's snapshot list, filtered by owner, plan and time), so the cache never widens it. Indexed
/// snapshots are searched in the Index cache, name by name, so each batch holds complete hits and arrives as soon as its
/// names are done; the others are read from the repository first, so the result never differs from walking every snapshot.
/// </summary>
internal sealed class SnapshotSearch
{
    /// <summary>How many matching names one cache query resolves into paths.</summary>
    private const int NamesPerBatch = 64;

    private static readonly char[] Separators = ['\\', '/'];

    private readonly IReadOnlyList<Scope> _scopes;
    private readonly NamePattern _pattern;
    private readonly TreeEntryType? _type;
    private readonly string? _folder;

    /// <param name="scopes">The snapshots to search, per repository.</param>
    /// <param name="pattern">The names to find.</param>
    /// <param name="type">Only entries of this type; <see langword="null"/> for any.</param>
    /// <param name="folder">Only entries inside this folder of the snapshots; <see langword="null"/> or empty for anywhere.</param>
    public SnapshotSearch(IReadOnlyList<Scope> scopes, NamePattern pattern, TreeEntryType? type, string? folder)
    {
        _scopes = scopes;
        _pattern = pattern;
        _type = type;
        var segments = (folder ?? string.Empty).Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _folder = segments.Length > 0 ? NamePattern.Fold(string.Join('\\', segments)) + "\\" : null;
    }

    /// <summary>One repository's snapshots to search, and the repository to read those not indexed yet from.</summary>
    public sealed record Scope(Guid RepositoryId, Repository Repository, IReadOnlyList<SnapshotInfo> Snapshots);

    /// <summary>One path of one repository and the snapshots that hold it, oldest first.</summary>
    public sealed record Hit(Guid RepositoryId, string Path, IReadOnlyList<Occurrence> Occurrences);

    /// <summary>A snapshot holding a hit, with the entry as it is there.</summary>
    public sealed record Occurrence(SnapshotInfo Snapshot, TreeEntryType Type, long? Size, DateTimeOffset? Mtime);

    /// <summary>Whether some snapshot searched was not indexed yet (known once the first batch is produced).</summary>
    public bool IndexBuilding { get; private set; }

    /// <summary>
    /// The hits in batches; every path appears in one batch only. <paramref name="cache"/> is <see langword="null"/> when
    /// the cache cannot be used: then every snapshot is read from the repository. <paramref name="requestIndexing"/> is
    /// told each repository with a snapshot not indexed yet.
    /// </summary>
    public async IAsyncEnumerable<IReadOnlyList<Hit>> RunAsync(
        IndexReader? cache, Action<Guid> requestIndexing, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requestIndexing);
        var indexed = new Dictionary<(Guid, string), SnapshotInfo>();
        var pending = new Dictionary<(Guid Repository, string Path), List<Occurrence>>();
        foreach (var scope in _scopes)
        {
            var cached = cache?.Snapshots(scope.RepositoryId).Select(s => s.Id).ToHashSet(StringComparer.Ordinal) ?? [];
            var unindexed = new List<SnapshotInfo>();
            foreach (var snapshot in scope.Snapshots)
            {
                if (cached.Contains(snapshot.Id))
                {
                    indexed[(scope.RepositoryId, snapshot.Id)] = snapshot;
                }
                else
                {
                    unindexed.Add(snapshot);
                }
            }

            if (unindexed.Count > 0)
            {
                IndexBuilding = true;
                requestIndexing(scope.RepositoryId);
                using var trees = new BrowseTrees(cache, scope.Repository.OpenTreeReaderAsync);
                foreach (var snapshot in unindexed)
                {
                    await WalkAsync(trees, scope.RepositoryId, snapshot, snapshot.Tree, string.Empty, pending, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (cache is not null && indexed.Count > 0)
        {
            foreach (var names in cache.MatchingNames(_pattern).Chunk(NamesPerBatch))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var found = new Dictionary<(Guid Repository, string Path), List<Occurrence>>();
                foreach (var row in cache.Occurrences(names, _type))
                {
                    if (indexed.TryGetValue((row.RepositoryId, row.SnapshotId), out var snapshot) && InFolder(row.Path))
                    {
                        Add(found, (row.RepositoryId, row.Path), new Occurrence(snapshot, row.Type, row.Size, row.Mtime));
                    }
                }

                // The same paths in snapshots not indexed yet belong to these hits.
                var batchNames = names.ToHashSet(StringComparer.Ordinal);
                foreach (var key in pending.Keys.Where(key => batchNames.Contains(LastSegment(key.Path))).ToList())
                {
                    foreach (var occurrence in pending[key])
                    {
                        Add(found, key, occurrence);
                    }

                    pending.Remove(key);
                }

                if (found.Count > 0)
                {
                    yield return Hits(found);
                }
            }
        }

        if (pending.Count > 0)
        {
            yield return Hits(pending);
        }
    }

    private async Task WalkAsync(
        BrowseTrees trees,
        Guid repositoryId,
        SnapshotInfo snapshot,
        string tree,
        string prefix,
        Dictionary<(Guid, string), List<Occurrence>> found,
        CancellationToken cancellationToken)
    {
        foreach (var item in await trees.EntriesAsync(tree, 0, int.MaxValue, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = prefix + item.Name;
            if ((_type is null || item.Type == _type) && InFolder(path) && _pattern.Matches(item.Name))
            {
                Add(found, (repositoryId, path), new Occurrence(snapshot, item.Type, item.Size, item.Mtime));
            }

            if (item.Type == TreeEntryType.Dir && MayHold(path))
            {
                await WalkAsync(trees, repositoryId, snapshot, item.Subtree!, path + "\\", found, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private bool InFolder(string path) => _folder is null || NamePattern.Fold(path).StartsWith(_folder, StringComparison.Ordinal);

    /// <summary>Whether folder <paramref name="path"/> may hold entries inside the searched folder.</summary>
    private bool MayHold(string path)
    {
        if (_folder is null)
        {
            return true;
        }

        var folded = NamePattern.Fold(path) + "\\";
        return folded.StartsWith(_folder, StringComparison.Ordinal) || _folder.StartsWith(folded, StringComparison.Ordinal);
    }

    private static string LastSegment(string path) => path[(path.LastIndexOf('\\') + 1)..];

    private static void Add(Dictionary<(Guid, string), List<Occurrence>> found, (Guid, string) key, Occurrence occurrence)
    {
        if (!found.TryGetValue(key, out var list))
        {
            list = [];
            found[key] = list;
        }

        list.Add(occurrence);
    }

    private static List<Hit> Hits(Dictionary<(Guid Repository, string Path), List<Occurrence>> found) =>
    [
        .. found
            .OrderBy(pair => pair.Key.Path, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Repository)
            .Select(pair => new Hit(
                pair.Key.Repository,
                pair.Key.Path,
                [.. pair.Value.OrderBy(o => o.Snapshot.Time).ThenBy(o => o.Snapshot.Id, StringComparer.Ordinal)])),
    ];
}
