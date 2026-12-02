using System.Text.Json;

namespace ShadowBackup.Format;

/// <summary>Deterministic encoding of tree blobs (docs/format.md §10): equal directories give equal bytes, hence equal Blob IDs.</summary>
internal static class TreeCodec
{
    public static byte[] Encode(IEnumerable<TreeNode> nodes)
    {
        var sorted = nodes.OrderBy(node => node.Name, StringComparer.Ordinal).ToList();
        for (var i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].Name == sorted[i - 1].Name)
            {
                throw new ArgumentException($"Duplicate node name '{sorted[i].Name}'.", nameof(nodes));
            }
        }

        return JsonSerializer.SerializeToUtf8Bytes(new TreeDocument(sorted), FormatJson.Default.TreeDocument);
    }

    /// <exception cref="RepositoryException"><see cref="RepositoryError.Corrupt"/> if the tree is malformed or has unsafe node names.</exception>
    public static IReadOnlyList<TreeNode> Decode(BlobId id, ReadOnlySpan<byte> plaintext)
    {
        TreeDocument document;
        try
        {
            document = FormatJson.Parse(plaintext, FormatJson.Default.TreeDocument);
        }
        catch (JsonException ex)
        {
            throw new RepositoryException(RepositoryError.Corrupt, $"Tree {id} is malformed.", ex);
        }

        foreach (var node in document.Nodes)
        {
            if (!IsSafeName(node.Name)
                || (node.Type == NodeType.File && node.Content is null)
                || (node.Type == NodeType.Dir && node.Subtree is null)
                || (node.Type is NodeType.Symlink or NodeType.Junction && string.IsNullOrEmpty(node.LinkTarget))
                || !Enum.IsDefined(node.Type))
            {
                throw new RepositoryException(RepositoryError.Corrupt, $"Tree {id} has an invalid node '{node.Name}'.");
            }
        }

        return document.Nodes;
    }

    /// <summary>A node name is one path segment: never empty, '.', '..', or containing a separator, colon or NUL.</summary>
    public static bool IsSafeName(string name) =>
        name is not ("" or "." or "..") && name.IndexOfAny(['/', '\\', ':', '\0']) < 0;
}
