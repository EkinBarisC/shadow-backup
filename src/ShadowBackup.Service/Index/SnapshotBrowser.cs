using System.Globalization;

namespace ShadowBackup.Service.Index;

/// <summary>
/// Lists a snapshot's tree a page at a time, depth-first with names in stored (ordinal) order, as the repository's own
/// listing does, and flags each file whose content differs from the same path in a previous snapshot. Trees come from
/// the Index cache when it holds them and from the repository otherwise (<see cref="BrowseTrees"/>), so the result is
/// the same either way. The cursor of a page is the number of entries listed before the next one.
/// </summary>
internal static class SnapshotBrowser
{
    private static readonly char[] Separators = ['\\', '/'];

    /// <summary>One listed entry.</summary>
    /// <param name="Path">The path inside the snapshot.</param>
    /// <param name="Item">The entry.</param>
    /// <param name="Changed">A file whose content the previous snapshot does not have at the same path.</param>
    public sealed record Entry(string Path, CachedItem Item, bool Changed);

    /// <summary>A page and the cursor of the next one (<see langword="null"/> after the last).</summary>
    public sealed record Page(IReadOnlyList<Entry> Entries, string? NextCursor);

    /// <summary>
    /// The page of <paramref name="path"/> (a folder, or a file to list alone) in the snapshot with root tree
    /// <paramref name="root"/>, compared with the snapshot with root <paramref name="previousRoot"/>.
    /// </summary>
    /// <remarks><paramref name="pageSize"/> is the most entries to list (0 for all); <paramref name="cursor"/> the previous page's.</remarks>
    /// <exception cref="FormatException">The cursor is not one this listing gave.</exception>
    /// <exception cref="RepositoryException"><see cref="RepositoryError.PathNotFound"/>, or a damaged repository.</exception>
    public static async Task<Page> BrowseAsync(
        BrowseTrees trees, string root, string? previousRoot, string? path, bool recursive, int pageSize, string cursor, CancellationToken cancellationToken)
    {
        var skip = ParseCursor(cursor);
        var take = pageSize > 0 ? pageSize : int.MaxValue;
        var tree = root;
        var previous = previousRoot;
        var prefix = "";
        var segments = (path ?? "").Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            var node = await trees.FindAsync(tree, segments[i], cancellationToken).ConfigureAwait(false) ?? throw NotFound(path!);
            var previousNode = previous is null ? null : await trees.FindExactAsync(previous, node.Name, cancellationToken).ConfigureAwait(false);
            if (node.Type == TreeEntryType.Dir)
            {
                tree = node.Subtree!;
                previous = previousNode?.Type == TreeEntryType.Dir ? previousNode.Subtree : null;
                prefix += node.Name + "\\";
            }
            else if (i == segments.Length - 1)
            {
                // A path naming a file lists just that file.
                IReadOnlyList<Entry> single = skip == 0 ? [new Entry(prefix + node.Name, node, Changed(node, previousNode))] : [];
                return new Page(single, null);
            }
            else
            {
                throw NotFound(path!);
            }
        }

        var listing = new Listing(trees, skip, take, cancellationToken);
        await listing.ListAsync(tree, previous, prefix, recursive).ConfigureAwait(false);
        return new Page(listing.Entries, listing.More ? (skip + listing.Entries.Count).ToString(CultureInfo.InvariantCulture) : null);
    }

    private static int ParseCursor(string cursor) =>
        cursor.Length == 0 ? 0
        : int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var skip) ? skip
        : throw new FormatException($"'{cursor}' is not a cursor of this listing.");

    /// <summary>A file is changed unless the previous snapshot has a file of the same content at its path.</summary>
    private static bool Changed(CachedItem item, CachedItem? previous) =>
        item.Type == TreeEntryType.File
        && (previous is not { Type: TreeEntryType.File } || !string.Equals(previous.Fingerprint, item.Fingerprint, StringComparison.Ordinal));

    private static RepositoryException NotFound(string path) =>
        new(RepositoryError.PathNotFound, $"The snapshot has no folder or file '{path}'.");

    /// <summary>Walks trees depth-first, skipping the entries of earlier pages and stopping after one past the page.</summary>
    private sealed class Listing(BrowseTrees trees, int skip, int take, CancellationToken cancellationToken)
    {
        private const int Chunk = 1000;
        private int _skip = skip;

        public List<Entry> Entries { get; } = [];

        public bool More { get; private set; }

        /// <summary>Lists <paramref name="tree"/>; returns <see langword="false"/> once the page is full.</summary>
        public async Task<bool> ListAsync(string tree, string? previous, string prefix, bool recursive)
        {
            // A tree equal to the previous snapshot's holds no change, all the way down.
            var unchanged = string.Equals(tree, previous, StringComparison.Ordinal);
            var from = recursive ? 0 : _skip;
            if (!recursive)
            {
                _skip = 0;
            }

            while (true)
            {
                var chunk = await trees.EntriesAsync(tree, from, Chunk, cancellationToken).ConfigureAwait(false);
                foreach (var item in chunk)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var listed = _skip == 0;
                    if (listed && Entries.Count == take)
                    {
                        More = true;
                        return false;
                    }

                    var descend = recursive && item.Type == TreeEntryType.Dir;
                    CachedItem? previousItem = null;
                    if (!unchanged && previous is not null && (descend || (listed && item.Type == TreeEntryType.File)))
                    {
                        previousItem = await trees.FindExactAsync(previous, item.Name, cancellationToken).ConfigureAwait(false);
                    }

                    if (listed)
                    {
                        Entries.Add(new Entry(prefix + item.Name, item, !unchanged && Changed(item, previousItem)));
                    }
                    else
                    {
                        _skip--;
                    }

                    if (descend)
                    {
                        var previousSubtree = unchanged ? item.Subtree : previousItem?.Type == TreeEntryType.Dir ? previousItem.Subtree : null;
                        if (!await ListAsync(item.Subtree!, previousSubtree, prefix + item.Name + "\\", recursive).ConfigureAwait(false))
                        {
                            return false;
                        }
                    }
                }

                if (chunk.Count < Chunk)
                {
                    return true;
                }

                from += chunk.Count;
            }
        }
    }
}

/// <summary>
/// The trees one browse reads: from the Index cache where it holds them, else from the repository (read once each and
/// kept for the call). The repository's tree reader is opened only if a tree is missing from the cache.
/// </summary>
internal sealed class BrowseTrees(IndexReader? cache, Func<CancellationToken, Task<TreeReader>> openReader) : IDisposable
{
    private readonly Dictionary<string, long?> _cachedIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (List<CachedItem> Items, Dictionary<string, CachedItem> ByName)> _read = new(StringComparer.Ordinal);
    private TreeReader? _reader;

    /// <summary>Up to <paramref name="limit"/> entries of <paramref name="tree"/> from position <paramref name="from"/>.</summary>
    public async Task<List<CachedItem>> EntriesAsync(string tree, int from, int limit, CancellationToken cancellationToken)
    {
        if (CachedId(tree) is { } id)
        {
            return cache!.Entries(id, from, limit);
        }

        var items = (await ReadAsync(tree, cancellationToken).ConfigureAwait(false)).Items;
        return [.. items.Skip(from).Take(limit)];
    }

    /// <summary>The entry named exactly <paramref name="name"/>, if any.</summary>
    public async Task<CachedItem?> FindExactAsync(string tree, string name, CancellationToken cancellationToken)
    {
        if (CachedId(tree) is { } id)
        {
            return cache!.Find(id, name);
        }

        return (await ReadAsync(tree, cancellationToken).ConfigureAwait(false)).ByName.GetValueOrDefault(name);
    }

    /// <summary>An exact match wins; otherwise a single case-insensitive match (Windows paths ignore case).</summary>
    public async Task<CachedItem?> FindAsync(string tree, string name, CancellationToken cancellationToken)
    {
        if (await FindExactAsync(tree, name, cancellationToken).ConfigureAwait(false) is { } exact)
        {
            return exact;
        }

        var all = await EntriesAsync(tree, 0, int.MaxValue, cancellationToken).ConfigureAwait(false);
        var matches = all.Where(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    public void Dispose() => _reader?.Dispose();

    private long? CachedId(string tree)
    {
        if (cache is null)
        {
            return null;
        }

        if (!_cachedIds.TryGetValue(tree, out var id))
        {
            id = cache.FindTree(tree);
            _cachedIds[tree] = id;
        }

        return id;
    }

    private async Task<(List<CachedItem> Items, Dictionary<string, CachedItem> ByName)> ReadAsync(string tree, CancellationToken cancellationToken)
    {
        if (!_read.TryGetValue(tree, out var read))
        {
            _reader ??= await openReader(cancellationToken).ConfigureAwait(false);
            var items = (await _reader.ReadTreeAsync(tree, cancellationToken).ConfigureAwait(false))
                .Select(item => new CachedItem(item.Name, item.Type, item.Size, item.Mtime, item.LinkTarget, item.ContentFingerprint, item.Subtree))
                .ToList();
            var byName = new Dictionary<string, CachedItem>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                byName.TryAdd(item.Name, item);
            }

            read = (items, byName);
            _read[tree] = read;
        }

        return read;
    }
}
