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
    /// <summary>The change source for the subfolder <paramref name="name"/> of this folder.</summary>
    ValueTask<IChangeSource> EnterAsync(string name, CancellationToken cancellationToken);

    /// <summary>The content of file <paramref name="name"/> if it is unchanged; <see langword="null"/> if it must be read.</summary>
    IReadOnlyList<BlobId>? FindUnchanged(string name, FileState current);
}

/// <summary>Treats every file as changed: the first backup, or <see cref="BackupRequest.ForceReread"/>.</summary>
internal sealed class ReadEverythingChangeSource : IChangeSource
{
    public static ReadEverythingChangeSource Instance { get; } = new();

    public ValueTask<IChangeSource> EnterAsync(string name, CancellationToken cancellationToken) => ValueTask.FromResult<IChangeSource>(this);

    public IReadOnlyList<BlobId>? FindUnchanged(string name, FileState current) => null;
}

/// <summary>
/// Compares files with the same path in the Parent snapshot: a file is unchanged if its size, last-write time,
/// change time and file ID all match and all of its content is still indexed. Parent trees are loaded lazily,
/// one folder at a time, as the walk enters them.
/// </summary>
internal sealed class ParentSnapshotChangeSource : IChangeSource
{
    private readonly BlobReader _reader;
    private readonly RepositoryIndex _index;
    private readonly Dictionary<string, TreeNode> _nodes;

    private ParentSnapshotChangeSource(BlobReader reader, RepositoryIndex index, IReadOnlyList<TreeNode> nodes)
    {
        _reader = reader;
        _index = index;
        _nodes = nodes.ToDictionary(node => node.Name, StringComparer.Ordinal);
    }

    /// <summary>The change source for the parent's root tree (one node per source).</summary>
    public static async Task<IChangeSource> OpenAsync(BlobReader reader, RepositoryIndex index, BlobId rootTree, CancellationToken cancellationToken) =>
        await LoadAsync(reader, index, rootTree, cancellationToken).ConfigureAwait(false);

    public async ValueTask<IChangeSource> EnterAsync(string name, CancellationToken cancellationToken) =>
        _nodes.TryGetValue(name, out var node) && node.Type == NodeType.Dir && node.Subtree is { } subtree
            ? await LoadAsync(_reader, _index, subtree, cancellationToken).ConfigureAwait(false)
            : ReadEverythingChangeSource.Instance;

    public IReadOnlyList<BlobId>? FindUnchanged(string name, FileState current) =>
        _nodes.TryGetValue(name, out var node)
        && node is { Type: NodeType.File, Content: { } content, Ctime: not null, FileId: not null }
        && node.Size == current.Size
        && node.Mtime == current.Mtime
        && node.Ctime == current.Ctime
        && node.FileId == current.FileId
        && content.All(_index.Contains)
            ? content
            : null;

    /// <summary>An unreadable parent tree only costs speed: its files are read again.</summary>
    private static async Task<IChangeSource> LoadAsync(BlobReader reader, RepositoryIndex index, BlobId tree, CancellationToken cancellationToken)
    {
        try
        {
            var plaintext = await reader.ReadAsync(tree, BlobType.Tree, cancellationToken).ConfigureAwait(false);
            return new ParentSnapshotChangeSource(reader, index, TreeCodec.Decode(tree, plaintext));
        }
        catch (RepositoryException ex) when (ex.Error == RepositoryError.Corrupt)
        {
            return ReadEverythingChangeSource.Instance;
        }
    }
}
