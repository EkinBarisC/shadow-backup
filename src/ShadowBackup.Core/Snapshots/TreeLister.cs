using ShadowBackup.Format;
using ShadowBackup.Packs;

namespace ShadowBackup.Snapshots;

/// <summary>Lists a snapshot's tree, or the part of it under one folder. Every tree blob is verified as it is read.</summary>
internal sealed class TreeLister(BlobReader reader, SnapshotStore snapshots)
{
    private static readonly char[] Separators = ['\\', '/'];

    public async Task<TreeListing> ListAsync(TreeListRequest request, CancellationToken cancellationToken)
    {
        var snapshotId = await snapshots.ResolveAsync(request.SnapshotId, cancellationToken).ConfigureAwait(false);
        var snapshot = await snapshots.ReadAsync(snapshotId, cancellationToken).ConfigureAwait(false);
        var entries = new List<TreeEntry>();

        var treeId = snapshot.Tree;
        var prefix = "";
        var segments = (request.Path ?? "").Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            var node = FindNode(await ReadTreeAsync(treeId, cancellationToken).ConfigureAwait(false), segments[i])
                ?? throw NotFound(request.Path!);
            var path = prefix + node.Name;
            if (node.Type == NodeType.Dir)
            {
                treeId = node.Subtree!.Value;
                prefix = path + "\\";
            }
            else if (i == segments.Length - 1)
            {
                // A path naming a file lists just that file.
                entries.Add(ToEntry(path, node));
                return new TreeListing(snapshotId, entries);
            }
            else
            {
                throw NotFound(request.Path!);
            }
        }

        await ListTreeAsync(treeId, prefix, request.Recursive, entries, cancellationToken).ConfigureAwait(false);
        return new TreeListing(snapshotId, entries);
    }

    private async Task ListTreeAsync(BlobId treeId, string prefix, bool recursive, List<TreeEntry> entries, CancellationToken cancellationToken)
    {
        foreach (var node in await ReadTreeAsync(treeId, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = prefix + node.Name;
            entries.Add(ToEntry(path, node));
            if (recursive && node.Type == NodeType.Dir)
            {
                await ListTreeAsync(node.Subtree!.Value, path + "\\", recursive, entries, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<IReadOnlyList<TreeNode>> ReadTreeAsync(BlobId treeId, CancellationToken cancellationToken) =>
        TreeCodec.Decode(treeId, await reader.ReadAsync(treeId, BlobType.Tree, cancellationToken).ConfigureAwait(false));

    /// <summary>An exact match wins; otherwise a single case-insensitive match (Windows paths ignore case).</summary>
    private static TreeNode? FindNode(IReadOnlyList<TreeNode> nodes, string name)
    {
        var exact = nodes.FirstOrDefault(node => string.Equals(node.Name, name, StringComparison.Ordinal));
        if (exact is not null)
        {
            return exact;
        }

        var matches = nodes.Where(node => string.Equals(node.Name, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static TreeEntry ToEntry(string path, TreeNode node) => node.Type switch
    {
        NodeType.Dir => new TreeEntry(path, TreeEntryType.Dir, null, node.Mtime),
        NodeType.File => new TreeEntry(path, TreeEntryType.File, node.Size, node.Mtime),
        NodeType.Symlink => new TreeEntry(path, TreeEntryType.Symlink, null, node.Mtime) { LinkTarget = node.LinkTarget },
        NodeType.Junction => new TreeEntry(path, TreeEntryType.Junction, null, node.Mtime) { LinkTarget = node.LinkTarget },
        _ => throw new RepositoryException(RepositoryError.UnsupportedFormat, $"'{path}' cannot be listed: {TreeCodec.UnknownTypeMessage(node)}"),
    };

    private static RepositoryException NotFound(string path) =>
        new(RepositoryError.PathNotFound, $"The snapshot has no folder or file '{path}'.");
}
