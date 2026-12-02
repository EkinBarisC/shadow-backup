using System.Diagnostics;

using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Snapshots;

namespace ShadowBackup.Runs;

/// <summary>Restores a whole snapshot into an empty target folder. Every blob is verified as it is read.</summary>
internal sealed class RestoreRun(BlobReader reader, SnapshotStore snapshots)
{
    private long _files;
    private long _dirs;
    private long _bytesWritten;
    private readonly List<RunWarning> _warnings = [];

    public async Task<RestoreResult> RunAsync(RestoreRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stopwatch = Stopwatch.StartNew();
        var snapshotId = await snapshots.ResolveAsync(request.SnapshotId, cancellationToken).ConfigureAwait(false);
        var snapshot = await snapshots.ReadAsync(snapshotId, cancellationToken).ConfigureAwait(false);

        var target = Path.GetFullPath(request.TargetPath);
        if (Directory.Exists(target) ? Directory.EnumerateFileSystemEntries(target).Any() : File.Exists(target))
        {
            throw new RepositoryException(RepositoryError.TargetNotEmpty, $"The restore target '{request.TargetPath}' is not an empty folder.");
        }

        Directory.CreateDirectory(target);
        await RestoreTreeAsync(snapshot.Tree, target, cancellationToken).ConfigureAwait(false);

        var summary = new RestoreSummary(_files, _dirs, _bytesWritten, stopwatch.Elapsed);
        var outcome = _warnings.Count == 0 ? RunOutcome.Succeeded : RunOutcome.CompletedWithWarnings;
        return new RestoreResult(outcome, snapshotId, summary, [.. _warnings]);
    }

    private async Task RestoreTreeAsync(BlobId treeId, string folder, CancellationToken cancellationToken)
    {
        var nodes = TreeCodec.Decode(treeId, await reader.ReadAsync(treeId, BlobType.Tree, cancellationToken).ConfigureAwait(false));
        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Join(folder, node.Name);
            switch (node.Type)
            {
                case NodeType.Dir:
                    Directory.CreateDirectory(path);
                    _dirs++;
                    await RestoreTreeAsync(node.Subtree!.Value, path, cancellationToken).ConfigureAwait(false);
                    ApplyMetadata(new DirectoryInfo(path), node);
                    break;
                case NodeType.File:
                    await RestoreFileAsync(node.Content!, path, cancellationToken).ConfigureAwait(false);
                    ApplyMetadata(new FileInfo(path), node);
                    break;
                case NodeType.Symlink:
                case NodeType.Junction:
                    RestoreLink(node, path);
                    break;
                default:
                    throw new RepositoryException(RepositoryError.Corrupt, $"Tree {treeId} has a node of unknown type.");
            }
        }
    }

    /// <summary>
    /// Recreates a symlink or junction exactly as stored; its target is not checked and never restored through.
    /// Symlinks need the create-symlink privilege or Developer Mode; without it the link is skipped with a warning.
    /// </summary>
    private void RestoreLink(TreeNode node, string path)
    {
        var isDirectory = node.Type == NodeType.Junction || ((FileAttributes)(node.Attributes ?? 0)).HasFlag(FileAttributes.Directory);
        try
        {
            FileSystemInfo link = node.Type == NodeType.Junction ? CreateJunction(path, node.LinkTarget!)
                : isDirectory ? Directory.CreateSymbolicLink(path, node.LinkTarget!)
                : File.CreateSymbolicLink(path, node.LinkTarget!);
            ApplyMetadata(link, node);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warnings.Add(new RunWarning(path, $"Cannot recreate the {(node.Type == NodeType.Junction ? "junction" : "symlink")} to '{node.LinkTarget}': {ex.Message}"));
        }
    }

    private static DirectoryInfo CreateJunction(string path, string target)
    {
        Links.CreateJunction(path, target);
        return new DirectoryInfo(path);
    }

    /// <summary>
    /// Re-applies timestamps, then attributes (read-only last, so it cannot block the timestamps).
    /// Folders get theirs after their contents, since creating children changes a folder's modified time.
    /// </summary>
    private static void ApplyMetadata(FileSystemInfo info, TreeNode node)
    {
        if (node.Btime is { } btime)
        {
            info.CreationTimeUtc = btime.UtcDateTime;
        }

        if (node.Mtime is { } mtime)
        {
            info.LastWriteTimeUtc = mtime.UtcDateTime;
        }

        if (node.Attributes is { } attributes)
        {
            var settable = (FileAttributes)attributes & SettableAttributes;
            info.Attributes = settable == 0 ? FileAttributes.Normal : settable;
        }
    }

    /// <summary>The attributes SetFileAttributes can apply; the others (directory, compressed, sparse...) follow from how the entry is created.</summary>
    private const FileAttributes SettableAttributes =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive
        | FileAttributes.Temporary | FileAttributes.Offline | FileAttributes.NotContentIndexed;

    private async Task RestoreFileAsync(IReadOnlyList<BlobId> content, string path, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            foreach (var blobId in content)
            {
                byte[] chunk;
                try
                {
                    chunk = await reader.ReadAsync(blobId, BlobType.Data, cancellationToken).ConfigureAwait(false);
                }
                catch (RepositoryException ex) when (ex.Error == RepositoryError.Corrupt)
                {
                    throw new RepositoryException(RepositoryError.Corrupt, $"Cannot restore '{path}': {ex.Message}", ex);
                }

                await stream.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
                _bytesWritten += chunk.Length;
            }
        }

        _files++;
    }
}
