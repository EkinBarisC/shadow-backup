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
        return new RestoreResult(RunOutcome.Succeeded, snapshotId, summary, []);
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
                    break;
                case NodeType.File:
                    await RestoreFileAsync(node.Content!, path, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    throw new RepositoryException(RepositoryError.Corrupt, $"Tree {treeId} has a node of unknown type.");
            }
        }
    }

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
