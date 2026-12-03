using System.Security.Cryptography;

using ShadowBackup.Compression;
using ShadowBackup.Format;
using ShadowBackup.Packs;

namespace ShadowBackup;

/// <summary>
/// Reads a repository's trees by their Blob IDs, verifying each one. Trees are content-addressed: an unchanged folder
/// keeps its tree ID from snapshot to snapshot, which is what lets a cache store it once. Not thread-safe; dispose it
/// when done. Open one with <see cref="Repository.OpenTreeReaderAsync"/>.
/// </summary>
public sealed class TreeReader : IDisposable
{
    private readonly BlobReader _reader;
    private readonly ICompressor _compressor;

    internal TreeReader(BlobReader reader, ICompressor compressor)
    {
        _reader = reader;
        _compressor = compressor;
    }

    /// <summary>The entries of tree <paramref name="treeId"/>, in stored order (names sorted ordinally).</summary>
    /// <exception cref="RepositoryException">
    /// <see cref="RepositoryError.Corrupt"/> if the tree is missing or damaged; <see cref="RepositoryError.UnsupportedFormat"/>
    /// if it holds an entry type this version does not know.
    /// </exception>
    public async Task<IReadOnlyList<TreeItem>> ReadTreeAsync(string treeId, CancellationToken cancellationToken = default)
    {
        BlobId id;
        try
        {
            id = BlobId.Parse(treeId);
        }
        catch (FormatException ex)
        {
            throw new RepositoryException(RepositoryError.Corrupt, $"'{treeId}' is not a tree ID.", ex);
        }

        var nodes = TreeCodec.Decode(id, await _reader.ReadAsync(id, BlobType.Tree, cancellationToken).ConfigureAwait(false));
        return [.. nodes.Select(ToItem)];
    }

    public void Dispose() => _compressor.Dispose();

    private static TreeItem ToItem(TreeNode node) => node.Type switch
    {
        NodeType.Dir => new TreeItem(node.Name, TreeEntryType.Dir, null, node.Mtime) { Subtree = node.Subtree?.Hex },
        NodeType.File => new TreeItem(node.Name, TreeEntryType.File, node.Size, node.Mtime) { ContentFingerprint = Fingerprint(node.Content ?? []) },
        NodeType.Symlink => new TreeItem(node.Name, TreeEntryType.Symlink, null, node.Mtime) { LinkTarget = node.LinkTarget },
        NodeType.Junction => new TreeItem(node.Name, TreeEntryType.Junction, null, node.Mtime) { LinkTarget = node.LinkTarget },
        _ => throw new RepositoryException(RepositoryError.UnsupportedFormat, $"'{node.Name}' cannot be read: {TreeCodec.UnknownTypeMessage(node)}"),
    };

    /// <summary>SHA-256 over the chunk list's Blob IDs, truncated to 128 bits: equal exactly when the content is.</summary>
    private static string Fingerprint(IReadOnlyList<BlobId> content)
    {
        var ids = new byte[content.Count * BlobId.Size];
        for (var i = 0; i < content.Count; i++)
        {
            content[i].WriteBytes(ids.AsSpan(i * BlobId.Size, BlobId.Size));
        }

        return Convert.ToHexStringLower(SHA256.HashData(ids).AsSpan(0, 16));
    }
}

/// <summary>One entry of a tree as <see cref="TreeReader"/> reads it.</summary>
/// <param name="Name">The entry's name (one path segment).</param>
/// <param name="Type">File, folder, symlink or junction.</param>
/// <param name="Size">File size in bytes; <see langword="null"/> for folders and links.</param>
/// <param name="Mtime">Last-write time, if stored.</param>
public sealed record TreeItem(string Name, TreeEntryType Type, long? Size, DateTimeOffset? Mtime)
{
    /// <summary>A link's target exactly as stored; <see langword="null"/> for files and folders.</summary>
    public string? LinkTarget { get; init; }

    /// <summary>A folder's tree ID; <see langword="null"/> for other entries.</summary>
    public string? Subtree { get; init; }

    /// <summary>
    /// A file's content fingerprint (32 hex characters, a hash of its chunk list): two versions of a file have the same
    /// fingerprint exactly when their content is the same. <see langword="null"/> for folders and links.
    /// </summary>
    public string? ContentFingerprint { get; init; }
}
