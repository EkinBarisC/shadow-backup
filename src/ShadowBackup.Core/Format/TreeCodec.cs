using System.Text.Json;

namespace ShadowBackup.Format;

/// <summary>Deterministic encoding of tree blobs (docs/format.md §10): equal directories give equal bytes, hence equal Blob IDs.</summary>
internal static class TreeCodec
{
    public static byte[] Encode(IEnumerable<TreeNode> nodes)
    {
        var sorted = nodes.OrderBy(node => node.Name, StringComparer.Ordinal)
            .Select(node => node.Streams is { Count: > 1 } streams ? node with { Streams = [.. streams.OrderBy(stream => stream.Name, StringComparer.Ordinal)] } : node)
            .ToList();
        for (var i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].Name == sorted[i - 1].Name)
            {
                throw new ArgumentException($"Duplicate node name '{sorted[i].Name}'.", nameof(nodes));
            }
        }

        if (sorted.Find(node => node.Type == NodeType.Unknown) is { } unknown)
        {
            throw new ArgumentException($"Node '{unknown.Name}' has a type this version does not know and cannot be written.", nameof(nodes));
        }

        return JsonSerializer.SerializeToUtf8Bytes(new TreeDocument(sorted), FormatJson.Default.TreeDocument);
    }

    /// <summary>
    /// Decodes a tree blob. Following docs/format.md §15, a node keeps the names of properties this version does not know
    /// (<see cref="TreeNode.UnknownProperties"/>), and a node of a type it does not know is returned as
    /// <see cref="NodeType.Unknown"/> with its stored <see cref="TreeNode.UnknownType"/>, for the caller to report by path.
    /// </summary>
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
                || (node.Streams is { } streams && !streams.All(stream => IsSafeStreamName(stream.Name) && stream.Content is not null)))
            {
                throw new RepositoryException(RepositoryError.Corrupt, $"Tree {id} has an invalid node '{node.Name}'.");
            }
        }

        if (!document.Nodes.Any(node => node.ExtensionData is not null || node.Type == NodeType.Unknown))
        {
            return document.Nodes;
        }

        var types = document.Nodes.Any(node => node.Type == NodeType.Unknown) ? StoredTypes(plaintext) : null;
        return [.. document.Nodes.Select((node, i) => WithUnknownPropertyNames(node) with
        {
            UnknownType = node.Type == NodeType.Unknown ? types![i] : null,
        })];
    }

    /// <summary>The <c>type</c> string of every node, in stored order; only needed (and parsed again) for unknown types.</summary>
    private static string[] StoredTypes(ReadOnlySpan<byte> plaintext)
    {
        var reader = new Utf8JsonReader(plaintext);
        using var document = JsonDocument.ParseValue(ref reader);
        return [.. document.RootElement.GetProperty("nodes").EnumerateArray().Select(node => node.GetProperty("type").GetString()!)];
    }

    /// <summary>
    /// Keeps the names of properties this version does not know (docs/format.md §15) and the Blob IDs their values may
    /// reference, not the values themselves.
    /// </summary>
    private static TreeNode WithUnknownPropertyNames(TreeNode node)
    {
        if (node.ExtensionData is not { Count: > 0 } extra)
        {
            return node with { ExtensionData = null };
        }

        var references = new List<BlobId>();
        foreach (var value in extra.Values)
        {
            CollectBlobIds(value, references);
        }

        return node with
        {
            ExtensionData = null,
            UnknownProperties = [.. extra.Keys.Order(StringComparer.Ordinal)],
            UnknownReferences = references.Count > 0 ? references : null,
        };
    }

    private static void CollectBlobIds(JsonElement value, List<BlobId> references)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String when value.GetString() is { Length: BlobId.Size * 2 } hex && hex.All(char.IsAsciiHexDigitLower):
                references.Add(BlobId.Parse(hex));
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    CollectBlobIds(item, references);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    CollectBlobIds(property.Value, references);
                }

                break;
        }
    }

    /// <summary>Why a node of <see cref="NodeType.Unknown"/> type cannot be used, for messages that name its path.</summary>
    public static string UnknownTypeMessage(TreeNode node) =>
        $"its type '{node.UnknownType}' is not known to this version of shadow-backup; a newer version wrote it.";

    /// <summary>Every data blob a node references through properties this version knows: content, security descriptor and streams.</summary>
    public static IEnumerable<BlobId> DataBlobs(TreeNode node)
    {
        foreach (var blob in node.Content ?? [])
        {
            yield return blob;
        }

        if (node.SecurityDescriptor is { } descriptor)
        {
            yield return descriptor;
        }

        foreach (var blob in (node.Streams ?? []).SelectMany(stream => stream.Content))
        {
            yield return blob;
        }
    }

    /// <summary>A stream name is never empty and has no separator, colon or NUL (docs/format.md §10).</summary>
    public static bool IsSafeStreamName(string name) =>
        !string.IsNullOrEmpty(name) && name.IndexOfAny(['/', '\\', ':', '\0']) < 0;

    /// <summary>A node name is one path segment: never empty, '.', '..', or containing a separator, colon or NUL.</summary>
    public static bool IsSafeName(string name) =>
        name is not ("" or "." or "..") && name.IndexOfAny(['/', '\\', ':', '\0']) < 0;
}
