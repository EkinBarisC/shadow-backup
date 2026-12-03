namespace ShadowBackup.Service.Index;

/// <summary>
/// File history: the distinct versions of one file across a set of snapshots, grouped by content fingerprint (equal
/// exactly when the content is), oldest first. Trees come from <see cref="BrowseTrees"/> (the Index cache where it holds
/// them, else the repository), so the result is the same either way; snapshots sharing a root tree are resolved once.
/// </summary>
internal static class FileHistory
{
    private static readonly char[] Separators = ['\\', '/'];

    /// <summary>A snapshot that holds a version, with the file's path as stored there.</summary>
    public sealed record Holder(SnapshotInfo Snapshot, string Path);

    /// <summary>One distinct content: its size and the mtime of its earliest holder; holders oldest first.</summary>
    public sealed record Version(string Fingerprint, long Size, DateTimeOffset? Mtime, IReadOnlyList<Holder> Holders);

    /// <summary>
    /// The versions of the file at <paramref name="path"/> (each segment matched like Browse: exact name first, otherwise
    /// one case-insensitive match) in <paramref name="snapshots"/>. A snapshot without a file there is left out.
    /// </summary>
    public static async Task<IReadOnlyList<Version>> OfAsync(
        BrowseTrees trees, IEnumerable<SnapshotInfo> snapshots, string path, CancellationToken cancellationToken)
    {
        var segments = path.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        var byRoot = new Dictionary<string, (string Path, CachedItem Item)?>(StringComparer.Ordinal);
        var versions = new List<(CachedItem First, List<Holder> Holders)>();
        var byFingerprint = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var snapshot in snapshots.OrderBy(s => s.Time).ThenBy(s => s.Id, StringComparer.Ordinal))
        {
            if (!byRoot.TryGetValue(snapshot.Tree, out var found))
            {
                found = await FindFileAsync(trees, snapshot.Tree, segments, cancellationToken).ConfigureAwait(false);
                byRoot[snapshot.Tree] = found;
            }

            if (found is not var (filePath, item))
            {
                continue;
            }

            var fingerprint = item.Fingerprint ?? string.Empty;
            if (!byFingerprint.TryGetValue(fingerprint, out var index))
            {
                index = versions.Count;
                byFingerprint[fingerprint] = index;
                versions.Add((item, []));
            }

            versions[index].Holders.Add(new Holder(snapshot, filePath));
        }

        return [.. versions.Select(v => new Version(v.First.Fingerprint ?? string.Empty, v.First.Size ?? 0, v.First.Mtime, v.Holders))];
    }

    private static async Task<(string Path, CachedItem Item)?> FindFileAsync(
        BrowseTrees trees, string root, string[] segments, CancellationToken cancellationToken)
    {
        var tree = root;
        var prefix = "";
        for (var i = 0; i < segments.Length; i++)
        {
            var node = await trees.FindAsync(tree, segments[i], cancellationToken).ConfigureAwait(false);
            if (node is null)
            {
                return null;
            }

            if (i == segments.Length - 1)
            {
                return node.Type == TreeEntryType.File ? (prefix + node.Name, node) : null;
            }

            if (node.Type != TreeEntryType.Dir)
            {
                return null;
            }

            tree = node.Subtree!;
            prefix += node.Name + "\\";
        }

        return null;
    }
}
