using System.Diagnostics;

using ShadowBackup.FileSystem;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Snapshots;

namespace ShadowBackup.Runs;

/// <summary>
/// Restores a Snapshot, or selected paths of it, into a target folder. Every blob is authenticated as it is read; a file
/// whose data is damaged is reported by path and not written, and the restore carries on with the rest.
/// </summary>
/// <remarks>
/// Two passes: the first reads every selected tree (checking the selection and measuring totals for progress), the
/// second writes. Files are written to a hidden temporary file next to their destination and moved into place only once
/// every chunk has been verified, so a damaged, failed or cancelled file never leaves partial content behind and
/// <see cref="ConflictPolicy.Overwrite"/> never destroys the old file before the new one is complete.
/// </remarks>
internal sealed class RestoreRun(BlobReader reader, SnapshotStore snapshots, IProgress<RestoreProgress>? progress, IFileSystemMetadata fileSystem)
{
    private const string TempSuffix = ".sb-restore";

    private readonly Dictionary<BlobId, IReadOnlyList<TreeNode>?> _trees = [];
    private readonly List<RunWarning> _warnings = [];
    private ConflictPolicy _policy;
    private bool _restoreDescriptors;
    private long _files;
    private long _dirs;
    private long _bytesWritten;
    private long _skipped;
    private long _keptBoth;
    private long _failed;
    private long _filesTotal;
    private long _bytesTotal;
    private long _filesDone;
    private long _bytesDone;

    public async Task<RestoreResult> RunAsync(RestoreRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stopwatch = Stopwatch.StartNew();
        var snapshotId = await snapshots.ResolveAsync(request.SnapshotId, cancellationToken).ConfigureAwait(false);
        var snapshot = await snapshots.ReadAsync(snapshotId, cancellationToken).ConfigureAwait(false);
        var selection = Selection.Parse(request.Paths);

        var target = Path.GetFullPath(request.TargetPath);
        if (request.Conflicts is null && (Directory.Exists(target) ? Directory.EnumerateFileSystemEntries(target).Any() : File.Exists(target)))
        {
            throw new RepositoryException(
                RepositoryError.TargetNotEmpty,
                $"The restore target '{request.TargetPath}' is not an empty folder. Choose a conflict policy to restore into it.");
        }

        if (File.Exists(target))
        {
            throw new RepositoryException(RepositoryError.TargetNotEmpty, $"The restore target '{request.TargetPath}' is a file.");
        }

        _policy = request.Conflicts ?? ConflictPolicy.Skip;
        _restoreDescriptors = request.RestoreSecurityDescriptors;
        var cancelled = false;
        try
        {
            await LoadTreesAsync(snapshot.Tree, string.Empty, selection, cancellationToken).ConfigureAwait(false);
            var missing = selection.Unmatched().ToList();
            if (missing.Count > 0)
            {
                throw new RepositoryException(
                    RepositoryError.PathNotFound,
                    $"Snapshot {snapshotId} does not contain {string.Join(", ", missing.Select(path => $"'{path}'"))}.");
            }

            (_filesTotal, _bytesTotal) = Measure(snapshot.Tree, selection);
            Report(null);
            Directory.CreateDirectory(target);
            await RestoreTreeAsync(snapshot.Tree, target, string.Empty, selection, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;
        }

        var outcome = cancelled ? RunOutcome.Cancelled
            : _failed > 0 ? RunOutcome.Failed
            : _warnings.Count > 0 ? RunOutcome.CompletedWithWarnings
            : RunOutcome.Succeeded;
        var summary = new RestoreSummary(_files, _dirs, _bytesWritten, stopwatch.Elapsed) { FilesSkipped = _skipped, FilesFailed = _failed, FilesKeptBoth = _keptBoth };
        return new RestoreResult(outcome, snapshotId, summary, _warnings);
    }

    /// <summary>Reads (and caches) every tree the selection reaches, marking which selected paths exist.</summary>
    private async Task LoadTreesAsync(BlobId treeId, string relativePath, Selection selection, CancellationToken cancellationToken)
    {
        var nodes = await TryReadTreeAsync(treeId, relativePath, cancellationToken).ConfigureAwait(false);
        if (nodes is null)
        {
            // Damaged folder: already reported; do not also call its selected descendants missing.
            selection.MarkAllMatched();
            return;
        }

        foreach (var node in nodes)
        {
            var child = selection.Child(node.Name);
            if (child is null)
            {
                continue;
            }

            child.Matched = true;
            if (node.Type == NodeType.Dir)
            {
                await LoadTreesAsync(node.Subtree!.Value, Path.Join(relativePath, node.Name), child, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<IReadOnlyList<TreeNode>?> TryReadTreeAsync(BlobId treeId, string relativePath, CancellationToken cancellationToken)
    {
        if (_trees.TryGetValue(treeId, out var cached))
        {
            return cached;
        }

        IReadOnlyList<TreeNode>? nodes = null;
        try
        {
            nodes = TreeCodec.Decode(treeId, await reader.ReadAsync(treeId, BlobType.Tree, cancellationToken).ConfigureAwait(false));
        }
        catch (RepositoryException ex) when (ex.Error == RepositoryError.Corrupt)
        {
            _failed++;
            _warnings.Add(new RunWarning(relativePath.Length == 0 ? null : relativePath, WarningCodes.FolderNotRestored, $"Folder not restored: {ex.Message}", ex.Message));
        }

        _trees[treeId] = nodes;
        return nodes;
    }

    /// <summary>Files and bytes the selection covers below a loaded tree.</summary>
    private (long Files, long Bytes) Measure(BlobId treeId, Selection selection)
    {
        long files = 0, bytes = 0;
        foreach (var node in _trees.GetValueOrDefault(treeId) ?? [])
        {
            var child = selection.Child(node.Name);
            if (child is null)
            {
                continue;
            }

            if (node.Type == NodeType.Dir)
            {
                var (f, b) = Measure(node.Subtree!.Value, child);
                files += f;
                bytes += b;
            }
            else if (node.Type == NodeType.File && child.All)
            {
                files++;
                bytes += node.Size ?? 0;
            }
        }

        return (files, bytes);
    }

    private async Task RestoreTreeAsync(BlobId treeId, string folder, string relativePath, Selection selection, CancellationToken cancellationToken)
    {
        foreach (var node in _trees.GetValueOrDefault(treeId) ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            var child = selection.Child(node.Name);
            if (child is null)
            {
                continue;
            }

            var path = Path.Join(folder, node.Name);
            var relative = Path.Join(relativePath, node.Name);
            switch (node.Type)
            {
                case NodeType.Dir:
                    var existed = Directory.Exists(path);
                    var subfolder = PrepareFolder(path, relative, node.Subtree!.Value, child);
                    if (subfolder is not null)
                    {
                        await RestoreTreeAsync(node.Subtree!.Value, subfolder, relative, child, cancellationToken).ConfigureAwait(false);
                        if (!existed || subfolder != path)
                        {
                            await WriteStreamsAsync(subfolder, node, relative, cancellationToken).ConfigureAwait(false);
                            TryApplyMetadata(new DirectoryInfo(subfolder), node, relative);
                            await ApplyDescriptorAsync(subfolder, node, relative, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    break;
                case NodeType.File when child.All:
                    await RestoreFileAsync(node, path, relative, cancellationToken).ConfigureAwait(false);
                    break;
                case NodeType.File:
                    break;
                case NodeType.Symlink or NodeType.Junction when child.All:
                    RestoreLink(node, path, relative);
                    break;
                case NodeType.Symlink or NodeType.Junction:
                    break;
                default:
                    // A node type from a newer writer (docs/format.md §15): its data may be anywhere, so the entry counts as failed.
                    _failed++;
                    _warnings.Add(new RunWarning(relative, WarningCodes.UnknownTypeNotRestored, $"Not restored: {TreeCodec.UnknownTypeMessage(node)}", node.UnknownType ?? string.Empty));
                    break;
            }
        }
    }

    /// <summary>
    /// Recreates a symlink or junction exactly as stored; its target is not checked and never restored through.
    /// Symlinks need the create-symlink privilege or Developer Mode; without it the link is skipped with a warning.
    /// </summary>
    private void RestoreLink(TreeNode node, string path, string relative)
    {
        if (Path.Exists(path) || new FileInfo(path).LinkTarget is not null)
        {
            if (_policy != ConflictPolicy.KeepBoth)
            {
                if (_policy == ConflictPolicy.Overwrite)
                {
                    _warnings.Add(new RunWarning(relative, WarningCodes.LinkInTheWay, "Not restored: an entry with this name is in the way (links are never overwritten)."));
                }

                return;
            }

            path = FreeName(path, keepExtension: false);
        }

        var isDirectory = node.Type == NodeType.Junction || ((FileAttributes)(node.Attributes ?? 0)).HasFlag(FileAttributes.Directory);
        try
        {
            FileSystemInfo link = node.Type == NodeType.Junction ? CreateJunction(path, node.LinkTarget!)
                : isDirectory ? Directory.CreateSymbolicLink(path, node.LinkTarget!)
                : File.CreateSymbolicLink(path, node.LinkTarget!);
            TryApplyMetadata(link, node, relative);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warnings.Add(new RunWarning(
                relative,
                node.Type == NodeType.Junction ? WarningCodes.CannotRecreateJunction : WarningCodes.CannotRecreateSymlink,
                $"Cannot recreate the {(node.Type == NodeType.Junction ? "junction" : "symlink")} to '{node.LinkTarget}': {ex.Message}",
                node.LinkTarget ?? string.Empty,
                ex.Message));
        }
    }

    private DirectoryInfo CreateJunction(string path, string target)
    {
        fileSystem.CreateJunction(path, target);
        return new DirectoryInfo(path);
    }

    /// <summary>
    /// Applies <paramref name="node"/>'s metadata to a restored entry; a failure is a warning, the content stays restored.
    /// Metadata this version does not know (properties a later v1 writer added, docs/format.md §15) is one warning per entry.
    /// </summary>
    private void TryApplyMetadata(FileSystemInfo info, TreeNode node, string relative)
    {
        try
        {
            ApplyMetadata(info, node);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warnings.Add(new RunWarning(relative, WarningCodes.TimestampsNotRestored, $"Restored, but its timestamps or attributes could not be set: {ex.Message}", ex.Message));
        }

        if (node.UnknownProperties is { Count: > 0 } unknown)
        {
            _warnings.Add(new RunWarning(
                relative,
                WarningCodes.UnknownMetadataNotRestored,
                $"Restored without its {string.Join(", ", unknown)} metadata: the snapshot was written by a newer version of shadow-backup and this version cannot restore it.",
                string.Join(", ", unknown)));
        }
    }

    /// <summary>
    /// Applies the stored security descriptor of a restored file or folder when <see cref="RestoreRequest.RestoreSecurityDescriptors"/>
    /// asks for it: last, so a restrictive DACL cannot block the timestamps and attributes. A descriptor that cannot be
    /// read or applied is a warning for that entry.
    /// </summary>
    private async Task ApplyDescriptorAsync(string path, TreeNode node, string relative, CancellationToken cancellationToken)
    {
        if (!_restoreDescriptors || node.SecurityDescriptor is not { } descriptorId)
        {
            return;
        }

        try
        {
            var descriptor = await reader.ReadAsync(descriptorId, BlobType.Data, cancellationToken).ConfigureAwait(false);
            fileSystem.WriteSecurityDescriptor(path, descriptor);
        }
        catch (Exception ex) when (ex is RepositoryException { Error: RepositoryError.Corrupt } or IOException or UnauthorizedAccessException)
        {
            _warnings.Add(new RunWarning(relative, WarningCodes.SecurityNotRestored, $"Restored, but its security descriptor could not be applied: {ex.Message}", ex.Message));
        }
    }

    /// <summary>
    /// Writes the stored alternate data streams of a restored file or folder, always: after its main content, and before
    /// its timestamps and attributes (writing a stream changes the modified time, and read-only would block it). A stream
    /// that cannot be read from the repository or written is a warning for that entry; the other streams are still written.
    /// </summary>
    private async Task WriteStreamsAsync(string path, TreeNode node, string relative, CancellationToken cancellationToken)
    {
        foreach (var stored in node.Streams ?? [])
        {
            try
            {
                var stream = fileSystem.CreateStream(path, stored.Name);
                await using (stream.ConfigureAwait(false))
                {
                    foreach (var blobId in stored.Content)
                    {
                        var chunk = await reader.ReadAsync(blobId, BlobType.Data, cancellationToken).ConfigureAwait(false);
                        await stream.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is RepositoryException { Error: RepositoryError.Corrupt } or IOException or UnauthorizedAccessException)
            {
                _warnings.Add(new RunWarning(relative, WarningCodes.StreamNotRestored, $"Restored, but its alternate data stream '{stored.Name}' could not be written: {ex.Message}", stored.Name, ex.Message));
            }
        }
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

    /// <summary>Returns the folder to restore a directory node into, or null if the conflict policy skips it.</summary>
    private string? PrepareFolder(string path, string relative, BlobId subtree, Selection selection)
    {
        if (Directory.Exists(path))
        {
            return path;
        }

        if (File.Exists(path))
        {
            switch (_policy)
            {
                case ConflictPolicy.KeepBoth:
                    path = FreeName(path, keepExtension: false);
                    break;
                case ConflictPolicy.Overwrite:
                    _warnings.Add(new RunWarning(relative, WarningCodes.FileInTheWay, "Not restored: a file with this name is in the way."));
                    SkipFolder(subtree, selection, relative);
                    return null;
                default:
                    SkipFolder(subtree, selection, relative);
                    return null;
            }
        }

        Directory.CreateDirectory(path);
        _dirs++;
        return path;
    }

    private void SkipFolder(BlobId subtree, Selection selection, string relative)
    {
        var (files, bytes) = Measure(subtree, selection);
        _skipped += files;
        _filesDone += files;
        _bytesDone += bytes;
        Report(relative);
    }

    private async Task RestoreFileAsync(TreeNode node, string path, string relative, CancellationToken cancellationToken)
    {
        var size = node.Size ?? 0;
        var replace = false;
        var keptBoth = false;
        if (File.Exists(path) || Directory.Exists(path))
        {
            if (_policy == ConflictPolicy.KeepBoth)
            {
                path = FreeName(path, keepExtension: true);
                keptBoth = true;
            }
            else if (_policy == ConflictPolicy.Overwrite && !Directory.Exists(path))
            {
                replace = true;
            }
            else
            {
                if (_policy == ConflictPolicy.Overwrite)
                {
                    _warnings.Add(new RunWarning(relative, WarningCodes.FolderInTheWay, "Not restored: a folder with this name is in the way."));
                }

                _skipped++;
                FileDone(relative, size, 0);
                return;
            }
        }

        var temp = Path.Join(Path.GetDirectoryName(path), $".{Path.GetFileName(path)}.{Guid.NewGuid():N}{TempSuffix}");
        long written = 0;
        try
        {
            var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.Asynchronous);
            await using (stream.ConfigureAwait(false))
            {
                foreach (var blobId in node.Content!)
                {
                    var chunk = await reader.ReadAsync(blobId, BlobType.Data, cancellationToken).ConfigureAwait(false);
                    await stream.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
                    written += chunk.Length;
                    _bytesDone += chunk.Length;
                    Report(relative);
                }
            }

            File.Move(temp, path, overwrite: replace);
        }
        catch (Exception ex) when (IsInUse(ex, path, replace))
        {
            // Another program holds the existing file: nothing is damaged, the file is left as it is. Not skipped (that
            // is the conflict policy's): the warning says what happened.
            TryDelete(temp);
            _warnings.Add(new RunWarning(relative, WarningCodes.FileInUse, "Not restored: the file is in use by another program."));
            FileDone(relative, size, written);
            return;
        }
        catch (Exception ex) when (ex is RepositoryException { Error: RepositoryError.Corrupt } or IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            _failed++;
            _warnings.Add(new RunWarning(relative, WarningCodes.NotRestored, $"Not restored: {ex.Message}", ex.Message));
            FileDone(relative, size, written);
            return;
        }
        catch
        {
            TryDelete(temp);
            throw;
        }

        await WriteStreamsAsync(path, node, relative, cancellationToken).ConfigureAwait(false);
        TryApplyMetadata(new FileInfo(path), node, relative);
        await ApplyDescriptorAsync(path, node, relative, cancellationToken).ConfigureAwait(false);
        _files++;
        if (keptBoth)
        {
            _keptBoth++;
        }

        _bytesWritten += written;
        FileDone(relative, size, written);
    }

    /// <summary>
    /// Whether writing <paramref name="path"/> failed because another program has it open: a sharing or lock violation,
    /// or, when replacing it, the access denied Windows gives for a file held open without delete sharing (told apart
    /// from a real denial by opening the file for writing, as the holder would refuse).
    /// </summary>
    private static bool IsInUse(Exception ex, string path, bool replacing) => ex switch
    {
        IOException io => IsSharingViolation(io),
        UnauthorizedAccessException when replacing => IsHeldOpen(path),
        _ => false,
    };

    private static bool IsSharingViolation(IOException ex) => (ex.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation;

    private static bool IsHeldOpen(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (IOException ex)
        {
            return IsSharingViolation(ex);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    private void FileDone(string relative, long size, long bytesAlreadyCounted)
    {
        _filesDone++;
        _bytesDone += Math.Max(0, size - bytesAlreadyCounted);
        Report(relative);
    }

    private void Report(string? relative) =>
        progress?.Report(new RestoreProgress(_filesTotal, _bytesTotal, _filesDone, _bytesDone, relative));

    /// <summary><c>name (1).ext</c>, <c>name (2).ext</c>, ...: the first name not taken by a file or folder.</summary>
    private static string FreeName(string path, bool keepExtension)
    {
        var folder = Path.GetDirectoryName(path);
        var name = Path.GetFileName(path);
        var stem = keepExtension ? Path.GetFileNameWithoutExtension(name) : name;
        var extension = keepExtension ? Path.GetExtension(name) : string.Empty;
        for (var i = 1; ; i++)
        {
            var candidate = Path.Join(folder, $"{stem} ({i}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The selected paths as a trie of names. <see cref="All"/> marks a node whose whole subtree is selected.</summary>
    private sealed class Selection
    {
        private readonly Dictionary<string, Selection> _children = new(StringComparer.OrdinalIgnoreCase);

        private Selection(string path) => Path = path;

        public string Path { get; }

        public bool All { get; private set; }

        public bool Matched { get; set; }

        public static Selection Parse(IReadOnlyList<string> paths)
        {
            var root = new Selection(string.Empty) { All = paths.Count == 0, Matched = true };
            foreach (var path in paths)
            {
                var segments = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
                if (segments.Any(segment => !TreeCodec.IsSafeName(segment)))
                {
                    throw new RepositoryException(RepositoryError.PathNotFound, $"'{path}' is not a valid path within a snapshot.");
                }

                var node = root;
                for (var i = 0; i < segments.Length && !node.All; i++)
                {
                    if (!node._children.TryGetValue(segments[i], out var child))
                    {
                        child = new Selection(string.Join('/', segments[..(i + 1)]));
                        node._children.Add(segments[i], child);
                    }

                    node = child;
                }

                node.All = true;
                node._children.Clear();
            }

            return root;
        }

        /// <summary>The selection for an entry of this folder, or null if the entry is not selected.</summary>
        public Selection? Child(string name) => All ? this : _children.GetValueOrDefault(name);

        public void MarkAllMatched()
        {
            Matched = true;
            foreach (var child in _children.Values)
            {
                child.MarkAllMatched();
            }
        }

        public IEnumerable<string> Unmatched() =>
            _children.Values.SelectMany(child => child.Matched ? child.Unmatched() : [child.Path]);
    }
}
