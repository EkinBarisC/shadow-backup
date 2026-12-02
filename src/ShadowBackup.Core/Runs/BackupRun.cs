using System.Diagnostics;

using ShadowBackup.Chunking;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Snapshots;

namespace ShadowBackup.Runs;

/// <summary>
/// One backup Run (docs/format.md §13.1): walks the sources, stores file chunks and trees bottom-up through a
/// <see cref="BlobWriter"/>, flushes packs and the index, and only then writes the snapshot.
/// Links are never followed. Files unchanged since the Parent snapshot reuse its content without being read
/// (<see cref="IChangeSource"/>). Cancellation before the snapshot write leaves no snapshot.
/// </summary>
internal sealed class BackupRun(
    Chunker chunker,
    BlobWriter writer,
    BlobReader reader,
    RepositoryIndex index,
    SnapshotStore snapshots,
    IProgress<BackupProgress>? progress)
{
    private readonly List<RunWarning> _warnings = [];
    private long _files;
    private long _dirs;
    private long _bytesRead;
    private long _bytesReused;
    private ExcludeMatcher _excludes = new([]);

    public async Task<BackupResult> RunAsync(BackupRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stopwatch = Stopwatch.StartNew();
        var started = DateTimeOffset.UtcNow;
        var sources = ResolveSources(request.Sources);
        _excludes = new ExcludeMatcher(request.Excludes);
        var host = Environment.MachineName;
        var paths = sources.Select(source => source.Info.FullName).ToList();

        var parent = await snapshots.FindParentAsync(request.Plan?.Id, host, paths, cancellationToken).ConfigureAwait(false);
        var changes = parent is { } found && !request.ForceReread
            ? await ParentSnapshotChangeSource.OpenAsync(reader, index, found.Snapshot.Tree, cancellationToken).ConfigureAwait(false)
            : ReadEverythingChangeSource.Instance;

        var roots = new List<TreeNode>();
        foreach (var (name, info) in sources)
        {
            var node = info is DirectoryInfo directory
                ? await BackupDirectoryAsync(name, directory, changes, cancellationToken).ConfigureAwait(false)
                : await BackupFileAsync(name, (FileInfo)info, changes, cancellationToken).ConfigureAwait(false);
            if (node is not null)
            {
                roots.Add(node);
            }
        }

        var rootTree = await writer.AddAsync(BlobType.Tree, TreeCodec.Encode(roots), cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

        // Last point to cancel. The snapshot write itself is not interrupted, so a cancelled run never leaves a
        // visible snapshot and a run that wrote one never reports cancellation.
        cancellationToken.ThrowIfCancellationRequested();

        var outcome = _warnings.Count == 0 ? RunOutcome.Succeeded : RunOutcome.CompletedWithWarnings;
        var summary = new BackupSummary(_files, _dirs, _bytesRead, writer.BytesAdded, _warnings.Count, stopwatch.Elapsed);
        var snapshot = new SnapshotDocument(
            Time: started,
            Tree: rootTree,
            Parent: parent?.Id,
            Host: host,
            Paths: paths,
            Tags: [.. request.Tags],
            Outcome: outcome == RunOutcome.Succeeded ? "succeeded" : "completedWithWarnings",
            Summary: new SnapshotSummary(summary.Files, summary.Dirs, summary.BytesRead, summary.BytesAdded, summary.Warnings, (long)summary.Duration.TotalMilliseconds),
            Program: ProgramName)
        {
            Plan = request.Plan is { } plan ? new SnapshotPlanDocument(plan.Id, plan.Name) : null,
        };
        var snapshotId = await snapshots.WriteAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
        return new BackupResult(outcome, snapshotId, summary, [.. _warnings]);
    }

    private static string ProgramName =>
        $"ShadowBackup/{typeof(BackupRun).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"}";

    /// <summary>Each source becomes a top-level node named after its last path segment (a drive root after its letter).</summary>
    private static List<(string Name, FileSystemInfo Info)> ResolveSources(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            throw new RepositoryException(RepositoryError.InvalidSource, "No sources given.");
        }

        var sources = new List<(string Name, FileSystemInfo Info)>();
        foreach (var path in paths)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            FileSystemInfo info = Directory.Exists(full) ? new DirectoryInfo(full)
                : File.Exists(full) ? new FileInfo(full)
                : throw new RepositoryException(RepositoryError.InvalidSource, $"Source '{path}' does not exist.");
            var name = Path.GetFileName(full);
            if (name.Length == 0)
            {
                name = full.TrimEnd(':', '\\', '/').Replace(":", "", StringComparison.Ordinal);
            }

            if (!TreeCodec.IsSafeName(name) || sources.Any(source => string.Equals(source.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new RepositoryException(
                    RepositoryError.InvalidSource,
                    $"Source '{path}' has the same name as another source; back them up in separate snapshots or pick their parent folder.");
            }

            sources.Add((name, info));
        }

        return sources;
    }

    private async Task<TreeNode> BackupDirectoryAsync(string name, DirectoryInfo directory, IChangeSource changes, CancellationToken cancellationToken)
    {
        changes = await changes.EnterAsync(name, cancellationToken).ConfigureAwait(false);
        var nodes = new List<TreeNode>();
        IEnumerable<FileSystemInfo> entries;
        try
        {
            entries = [.. directory.EnumerateFileSystemInfos()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn(directory.FullName, $"Cannot list folder: {ex.Message}");
            entries = [];
        }

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_excludes.IsExcluded(entry.FullName))
            {
                // Never stored, so never carried over from the Parent snapshot either.
                continue;
            }

            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                var link = BackupLink(entry);
                if (link is not null)
                {
                    nodes.Add(link);
                }

                continue;
            }

            var node = entry is DirectoryInfo subdirectory
                ? await BackupDirectoryAsync(entry.Name, subdirectory, changes, cancellationToken).ConfigureAwait(false)
                : await BackupFileAsync(entry.Name, (FileInfo)entry, changes, cancellationToken).ConfigureAwait(false);
            if (node is not null)
            {
                nodes.Add(node);
            }
        }

        var subtree = await writer.AddAsync(BlobType.Tree, TreeCodec.Encode(nodes), cancellationToken).ConfigureAwait(false);
        _dirs++;
        Report(directory.FullName);

        // Enumeration metadata comes from the parent's directory index, which NTFS updates lazily for folders;
        // re-read it so unchanged folders always produce identical trees.
        directory.Refresh();
        return new TreeNode(name, NodeType.Dir)
        {
            Btime = Utc(directory.CreationTimeUtc),
            Mtime = Utc(directory.LastWriteTimeUtc),
            Attributes = (int)directory.Attributes,
            Subtree = subtree,
        };
    }

    /// <summary>
    /// Reuses the Parent snapshot's content if the change source says the file is unchanged, else stores its chunks;
    /// returns <see langword="null"/> with a warning if it cannot be read.
    /// Only reading the source is caught: a failure to write to the repository fails the run.
    /// </summary>
    private async Task<TreeNode?> BackupFileAsync(string name, FileInfo file, IChangeSource changes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FileState state;
        try
        {
            // Metadata is taken before the content: if the file changes while it is read, the next run sees a newer state.
            state = FileState.Read(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn(file.FullName, $"Cannot read file: {ex.Message}");
            return null;
        }

        var content = changes.FindUnchanged(name, state);
        long size;
        if (content is not null)
        {
            size = state.Size;
            _bytesReused += size;
        }
        else
        {
            var read = await ReadFileAsync(file, cancellationToken).ConfigureAwait(false);
            if (read is null)
            {
                return null;
            }

            (content, size) = read.Value;
        }

        _files++;
        Report(file.FullName);
        return new TreeNode(name, NodeType.File)
        {
            Size = size,
            Btime = state.Btime,
            Mtime = state.Mtime,
            Ctime = state.Ctime,
            Attributes = (int)state.Attributes,
            FileId = state.FileId,
            Content = content,
        };
    }

    private async Task<(IReadOnlyList<BlobId> Content, long Size)?> ReadFileAsync(FileInfo file, CancellationToken cancellationToken)
    {
        var content = new List<BlobId>();
        long size = 0;
        FileStream stream;
        try
        {
            stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0, FileOptions.SequentialScan | FileOptions.Asynchronous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn(file.FullName, $"Cannot read file: {ex.Message}");
            return null;
        }

        await using (stream.ConfigureAwait(false))
        {
            var chunks = chunker.ChunkAsync(stream, cancellationToken).GetAsyncEnumerator(cancellationToken);
            await using (chunks.ConfigureAwait(false))
            {
                while (true)
                {
                    try
                    {
                        if (!await chunks.MoveNextAsync().ConfigureAwait(false))
                        {
                            break;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Warn(file.FullName, $"Cannot read file: {ex.Message}");
                        return null;
                    }

                    content.Add(await writer.AddAsync(BlobType.Data, chunks.Current, cancellationToken).ConfigureAwait(false));
                    size += chunks.Current.Length;
                    _bytesRead += chunks.Current.Length;
                    Report(file.FullName);
                }
            }
        }

        return (content, size);
    }

    /// <summary>
    /// Records a symlink or junction as a link node; it is never followed. Other reparse points are skipped with a warning.
    /// </summary>
    private TreeNode? BackupLink(FileSystemInfo entry)
    {
        LinkKind kind;
        string? target;
        try
        {
            kind = Links.GetKind(entry);
            target = kind == LinkKind.None ? null : entry.LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn(entry.FullName, $"Cannot read link: {ex.Message}");
            return null;
        }

        if (string.IsNullOrEmpty(target))
        {
            Warn(entry.FullName, "Skipped a reparse point that is neither a symlink nor a junction (it is never followed).");
            return null;
        }

        FileState state;
        try
        {
            // FileState opens the link itself (never its target), like change detection does for files.
            state = FileState.Read(new FileInfo(entry.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn(entry.FullName, $"Cannot read link: {ex.Message}");
            return null;
        }

        // Links have no content, so they are never reused from the Parent snapshot: they are always recorded afresh.
        return new TreeNode(entry.Name, kind == LinkKind.Symlink ? NodeType.Symlink : NodeType.Junction)
        {
            Btime = state.Btime,
            Mtime = state.Mtime,
            Attributes = (int)state.Attributes,
            LinkTarget = target,
            Relative = kind == LinkKind.Symlink && !Path.IsPathFullyQualified(target) ? true : null,
        };
    }

    private void Report(string currentPath) =>
        progress?.Report(new BackupProgress(_files, _dirs, _bytesRead, _bytesReused, currentPath));

    private void Warn(string path, string message) => _warnings.Add(new RunWarning(path, message));

    private static DateTimeOffset Utc(DateTime utc) => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
}
