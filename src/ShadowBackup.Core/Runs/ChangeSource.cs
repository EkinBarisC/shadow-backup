using ShadowBackup.Format;
using ShadowBackup.Packs;

namespace ShadowBackup.Runs;

/// <summary>
/// Decides which files are unchanged and can reuse earlier content without being read (ADR 0013).
/// A change source is scoped to one folder of the walk; <see cref="EnterAsync"/> scopes it to a subfolder.
/// The v1 source compares with the Parent snapshot; a USN-journal source can replace it later.
/// </summary>
internal interface IChangeSource
{
    /// <summary>The change source for the subfolder <paramref name="name"/> of this folder, found at <paramref name="path"/> in the sources.</summary>
    ValueTask<IChangeSource> EnterAsync(string name, string path, CancellationToken cancellationToken);

    /// <summary>What file <paramref name="name"/> can reuse if it is unchanged; <see langword="null"/> if it must be read.</summary>
    UnchangedFile? FindUnchanged(string name, FileState current);
}

/// <summary>
/// What an unchanged file reuses: its <paramref name="Content"/>, and its <paramref name="Streams"/> (none when
/// <see langword="null"/>) unless <paramref name="StreamsKnown"/> is <see langword="false"/>: then only the content is
/// reused and the streams must be read.
/// </summary>
internal sealed record UnchangedFile(IReadOnlyList<BlobId> Content, IReadOnlyList<NodeStream>? Streams, bool StreamsKnown);

/// <summary>Treats every file as changed: the first backup, or <see cref="BackupRequest.ForceReread"/>.</summary>
internal sealed class ReadEverythingChangeSource : IChangeSource
{
    public static ReadEverythingChangeSource Instance { get; } = new();

    public ValueTask<IChangeSource> EnterAsync(string name, string path, CancellationToken cancellationToken) => ValueTask.FromResult<IChangeSource>(this);

    public UnchangedFile? FindUnchanged(string name, FileState current) => null;
}

/// <summary>
/// Compares files with the same path in the Parent snapshot: a file is unchanged if its size, last-write time,
/// change time and file ID all match and all of its content is still indexed. Its streams are reused too (a stream
/// change moves the change time), but only from a node that recorded them: a node with neither <c>streams</c> nor a
/// <c>securityDescriptor</c> was written before M2 read either, so its streams are unknown and read again (as are streams
/// with a blob no longer indexed). Parent trees are loaded lazily, one folder at a time, as the walk enters them. A parent tree that cannot be read only costs speed (its files are read
/// again), but it is reported through <c>warn</c>: it means the repository is damaged.
/// </summary>
internal sealed class ParentSnapshotChangeSource : IChangeSource
{
    private readonly BlobReader _reader;
    private readonly RepositoryIndex _index;
    private readonly Action<RunWarning> _warn;
    private readonly Dictionary<string, TreeNode> _nodes;

    private ParentSnapshotChangeSource(BlobReader reader, RepositoryIndex index, Action<RunWarning> warn, IReadOnlyList<TreeNode> nodes)
    {
        _reader = reader;
        _index = index;
        _warn = warn;
        _nodes = nodes.ToDictionary(node => node.Name, StringComparer.Ordinal);
    }

    /// <summary>The change source for the parent's root tree (one node per source).</summary>
    public static async Task<IChangeSource> OpenAsync(BlobReader reader, RepositoryIndex index, BlobId rootTree, Action<RunWarning> warn, CancellationToken cancellationToken) =>
        await LoadAsync(reader, index, rootTree, path: null, warn, cancellationToken).ConfigureAwait(false);

    public async ValueTask<IChangeSource> EnterAsync(string name, string path, CancellationToken cancellationToken) =>
        _nodes.TryGetValue(name, out var node) && node.Type == NodeType.Dir && node.Subtree is { } subtree
            ? await LoadAsync(_reader, _index, subtree, path, _warn, cancellationToken).ConfigureAwait(false)
            : ReadEverythingChangeSource.Instance;

    public UnchangedFile? FindUnchanged(string name, FileState current)
    {
        if (!_nodes.TryGetValue(name, out var node)
            || node is not { Type: NodeType.File, Content: { } content, Ctime: not null, FileId: not null }
            || node.Size != current.Size
            || node.Mtime != current.Mtime
            || node.Ctime != current.Ctime
            || node.FileId != current.FileId
            || !content.All(_index.Contains))
        {
            return null;
        }

        var streamsKnown = (node.Streams is not null || node.SecurityDescriptor is not null)
            && (node.Streams ?? []).All(stream => stream.Content.All(_index.Contains));
        return new UnchangedFile(content, node.Streams, streamsKnown);
    }

    private static async Task<IChangeSource> LoadAsync(
        BlobReader reader, RepositoryIndex index, BlobId tree, string? path, Action<RunWarning> warn, CancellationToken cancellationToken)
    {
        try
        {
            var plaintext = await reader.ReadAsync(tree, BlobType.Tree, cancellationToken).ConfigureAwait(false);
            return new ParentSnapshotChangeSource(reader, index, warn, TreeCodec.Decode(tree, plaintext));
        }
        catch (RepositoryException ex) when (ex.Error == RepositoryError.Corrupt)
        {
            warn(new RunWarning(path, WarningCodes.ParentTreeDamaged, $"The Parent snapshot's tree for this folder is damaged, so its files were read again; run verify. {ex.Message}", ex.Message));
            return ReadEverythingChangeSource.Instance;
        }
    }
}
