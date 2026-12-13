using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

using ShadowBackup.Chunking;
using ShadowBackup.FileSystem;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Pipelines;
using ShadowBackup.Snapshots;

namespace ShadowBackup.Runs;

/// <summary>
/// One backup Run (docs/format.md §13.1) as a staged pipeline over bounded channels:
/// scan (this walker: metadata, change detection) → read+chunk (<see cref="BackupPipelineOptions.Readers"/> files at
/// once) → hash → compress+encrypt → pack → write (the <see cref="BlobWriter"/> stages). Folder trees are stored
/// bottom-up as soon as their children have IDs; then packs and the index are flushed, and only then is the snapshot
/// written. Links are never followed. Files unchanged since the Parent snapshot reuse its content and streams without being read
/// (<see cref="IChangeSource"/>). Cancellation before the snapshot write leaves no snapshot; the first failing stage
/// fails the run with its error. <see cref="RunAsync"/> throws both; the caller turns them into a Cancelled or Failed
/// result with <see cref="EndedWithoutSnapshot"/>.
/// </summary>
internal sealed class BackupRun(
    Chunker chunker,
    Func<PipelineScope, BlobWriter> startWriter,
    BlobReader reader,
    RepositoryIndex index,
    SnapshotStore snapshots,
    IProgress<BackupProgress>? progress,
    BackupPipelineOptions options,
    IFileSystemMetadata fileSystem)
{
    private const string CannotListFolder = "Cannot list folder";
    private const string CannotReadFile = "Cannot read file";
    private const string CannotReadLink = "Cannot read link";
    private const string CannotReadDescriptor = "Cannot read the security descriptor";
    private const string CannotReadStreams = "Cannot read the alternate data streams";

    /// <summary>How many distinct descriptors <see cref="_descriptors"/> remembers before starting over (the writer still deduplicates).</summary>
    private const int DescriptorCacheSize = 4096;

    private readonly Lock _lock = new();
    private readonly List<RunWarning> _warnings = [];

    /// <summary>Descriptors already queued this run, by their bytes (Base64): most entries share a few ACLs. Only the scan stage uses it.</summary>
    private readonly Dictionary<string, Task<BlobId>> _descriptors = new(StringComparer.Ordinal);
    private long _files;
    private long _dirs;
    private long _bytesRead;
    private long _bytesReused;
    private ExcludeMatcher _excludes = new([]);
    private Func<SourceEntry, RunWarning?>? _readGate;

    /// <summary>The sources read somewhere else than where they are recorded (the source view), longest read path first.</summary>
    private Source[] _mapped = [];
    private bool _includeCloudOnlyFiles;
    private BlobWriter? _writer;
    private BackupProgress? _lastProgress;

    /// <summary>What the counting pass found; <see langword="null"/> until it finished (and for good when it failed).</summary>
    private (long Files, long Bytes)? _totals;

    /// <summary>Whether the counting pass gave up; then <see cref="_totals"/> stays <see langword="null"/>.</summary>
    private bool _countingFailed;

    public async Task<BackupResult> RunAsync(BackupRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stopwatch = Stopwatch.StartNew();
        var started = DateTimeOffset.UtcNow;
        var sources = ResolveSources(request.Sources, request.SourceView);
        _mapped = [.. sources.Where(source => !string.Equals(source.Path, source.Info.FullName, StringComparison.OrdinalIgnoreCase)).OrderByDescending(source => source.Info.FullName.Length)];
        _excludes = new ExcludeMatcher(request.Excludes);
        _readGate = request.ReadGate;
        _warnings.AddRange(request.SourceWarnings);
        _includeCloudOnlyFiles = request.IncludeCloudOnlyFiles;
        var host = Environment.MachineName;
        var paths = sources.Select(source => source.Path).ToList();

        var parent = await snapshots.FindParentAsync(request.Plan?.Id, host, paths, cancellationToken).ConfigureAwait(false);
        var changes = parent is { } found && !request.ForceReread
            ? await ParentSnapshotChangeSource.OpenAsync(reader, index, found.Snapshot.Tree, Warn, cancellationToken).ConfigureAwait(false)
            : ReadEverythingChangeSource.Instance;

        var (rootTree, bytesAdded) = await StoreAsync(sources, changes, cancellationToken).ConfigureAwait(false);

        // Last point to cancel. The snapshot write itself is not interrupted, so a cancelled run never leaves a
        // visible snapshot and a run that wrote one never reports cancellation.
        cancellationToken.ThrowIfCancellationRequested();

        var outcome = _warnings.Count == 0 ? RunOutcome.Succeeded : RunOutcome.CompletedWithWarnings;
        var summary = new BackupSummary(_files, _dirs, _bytesRead, bytesAdded, _warnings.Count, stopwatch.Elapsed);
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
            ShadowCopy = request.ShadowCopy ? true : null,
            OwnerSid = request.OwnerSid,
        };
        var snapshotId = await snapshots.WriteAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
        return new BackupResult(outcome, snapshotId, summary, [.. _warnings]);
    }

    /// <summary>
    /// The result of a run that ended without a snapshot (Failed or Cancelled), with the work <paramref name="run"/> did
    /// until then; <paramref name="run"/> is <see langword="null"/> when it ended before the run started.
    /// </summary>
    public static BackupResult EndedWithoutSnapshot(BackupRun? run, RunOutcome outcome, string? error, TimeSpan duration)
    {
        if (run is null)
        {
            return new BackupResult(outcome, null, new BackupSummary(0, 0, 0, 0, 0, duration), []) { Error = error };
        }

        lock (run._lock)
        {
            var summary = new BackupSummary(run._files, run._dirs, run._bytesRead, run._writer?.BytesAdded ?? 0, run._warnings.Count, duration);
            return new BackupResult(outcome, null, summary, [.. run._warnings]) { Error = error };
        }
    }

    private static string ProgramName =>
        $"ShadowBackup/{typeof(BackupRun).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"}";

    /// <summary>
    /// Runs the pipeline over the sources: stores every file and tree, then the packs and the index. Returns only once
    /// no stage is running any more, also when it fails (the lock is released right after).
    /// </summary>
    private async Task<(BlobId RootTree, long BytesAdded)> StoreAsync(
        List<Source> sources,
        IChangeSource changes,
        CancellationToken cancellationToken)
    {
        using var scope = new PipelineScope(cancellationToken);
        // Not disposed: folder tasks of a failed run may still release it after this returns.
        var pendingFolders = new SemaphoreSlim(options.PendingFolders);
        var writer = startWriter(scope);
        _writer = writer;

        // Alongside the scan, on the same flow (so in background mode too): metadata only, it never fails the run.
        var counting = Task.Run(() => CountOrGiveUp(sources, scope.Token), scope.Token);
        var files = Channel.CreateBounded<FileJob>(new BoundedChannelOptions(options.Readers * 2) { SingleWriter = true });
        var readers = Enumerable.Range(0, options.Readers).Select(_ => scope.Run(token => ReadFilesAsync(files.Reader, writer, scope, token))).ToArray();
        try
        {
            var walk = new Walk(writer, files.Writer, pendingFolders, scope.Token);
            var roots = new List<Task<TreeNode?>>();
            try
            {
                foreach (var (name, _, info) in sources)
                {
                    if (!MayRead(info))
                    {
                        continue;
                    }

                    roots.Add(info is DirectoryInfo directory
                        ? await ScanDirectoryAsync(name, directory, changes, walk).ConfigureAwait(false)
                        : await ScanFileAsync(name, (FileInfo)info, changes, walk).ConfigureAwait(false));
                }
            }
            finally
            {
                files.Writer.TryComplete();
            }

            var nodes = await Task.WhenAll(roots).ConfigureAwait(false);
            var rootTree = await (await writer.AddAsync(BlobType.Tree, TreeCodec.Encode([.. nodes.OfType<TreeNode>()])).ConfigureAwait(false)).ConfigureAwait(false);
            await Task.WhenAll(readers).ConfigureAwait(false);
            await writer.CompleteAsync().ConfigureAwait(false);

            // The count ends before the last report, so a run that counted always ends at its totals.
            await EndCountingAsync(counting).ConfigureAwait(false);
            ReportBytesAdded(writer.BytesAdded);
            return (rootTree, writer.BytesAdded);
        }
        catch (Exception ex)
        {
            // Prefer the error that started the failure over the cancellations it caused.
            scope.Fail(ex);
            scope.ThrowIfFailed();
            throw;
        }
        finally
        {
            await writer.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(readers).ConfigureAwait(false);
            await EndCountingAsync(counting).ConfigureAwait(false);
        }
    }

    /// <summary>Waits for the counting pass; however it ended (counted, failed, cancelled), the run goes on.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed count only leaves the totals unknown.")]
    private static async Task EndCountingAsync(Task counting)
    {
        try
        {
            await counting.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Unknown totals: the run carries on without a percent.
        }
    }

    /// <summary>Counts; when the count fails (not cancelled) it says so in the progress at once, and the run goes on.</summary>
    private void CountOrGiveUp(List<Source> sources, CancellationToken token)
    {
        try
        {
            Count(sources, token);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            lock (_lock)
            {
                _countingFailed = true;
                ReportCountEnd(sources);
            }

            throw;
        }
    }

    /// <summary>Reports the last progress again with how the count ended; call it holding the lock.</summary>
    private void ReportCountEnd(List<Source> sources)
    {
        // Before the scan reported anything it is at its first source.
        _lastProgress = WithTotals(_lastProgress ?? new BackupProgress(_files, _dirs, _bytesRead, _bytesReused, sources[0].Path) { BytesAdded = _writer?.BytesAdded ?? 0 });
        progress?.Report(_lastProgress);
    }

    /// <summary>
    /// The counting pass: walks the sources as the scan does (same excludes, read gate and entry kinds, links never
    /// followed) but reads metadata only, and never warns (the scan does). It counts what the scan reads: file content
    /// and the alternate data streams of files and folders (their sizes come from listing them). Once done, every later
    /// progress carries the totals and they are reported at once. An entry that cannot be inspected is left out, as the
    /// scan leaves it out; any other failure ends the count without totals.
    /// </summary>
    private void Count(List<Source> sources, CancellationToken token)
    {
        long files = 0;
        long bytes = 0;
        var folders = new Stack<DirectoryInfo>();
        foreach (var (_, _, info) in sources)
        {
            if (MayCount(info))
            {
                Add(info);
            }
        }

        while (folders.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            List<FileSystemInfo> entries;
            try
            {
                entries = [.. folder.EnumerateFileSystemInfos()];
            }
            catch (Exception ex) when (IsSourceError(ex))
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (_excludes.IsExcluded(Recorded(entry.FullName)) || !MayCount(entry))
                {
                    continue;
                }

                EntryKind kind;
                try
                {
                    kind = fileSystem.Classify(entry.FullName, entry.Attributes);
                }
                catch (Exception ex) when (IsSourceError(ex))
                {
                    continue;
                }

                if (IsBackedUp(kind))
                {
                    Add(entry);
                }
            }
        }

        lock (_lock)
        {
            _totals = (files, bytes);
            ReportCountEnd(sources);
        }

        // A folder is backed up without the streams it cannot list; a file is left out.
        void Add(FileSystemInfo entry)
        {
            var streams = StreamBytes(entry.FullName);
            if (entry is DirectoryInfo directory)
            {
                folders.Push(directory);
                bytes += streams ?? 0;
            }
            else if (streams is { } fileStreams)
            {
                files++;
                bytes += ((FileInfo)entry).Length + fileStreams;
            }
        }
    }

    /// <summary>Whether the scan backs up an entry of <paramref name="kind"/> (links aside, which it records, never follows).</summary>
    private bool IsBackedUp(EntryKind kind) =>
        kind is EntryKind.Regular or EntryKind.HydratedCloudPlaceholder || (kind == EntryKind.CloudPlaceholder && _includeCloudOnlyFiles);

    /// <summary>
    /// The size of the entry's alternate data streams that the scan stores (a name it cannot store is skipped), from their
    /// listing alone; <see langword="null"/> when they cannot be listed.
    /// </summary>
    private long? StreamBytes(string path)
    {
        try
        {
            return fileSystem.ListStreamSizes(path).Where(stream => TreeCodec.IsSafeStreamName(stream.Name)).Sum(stream => stream.Size);
        }
        catch (Exception ex) when (IsSourceError(ex))
        {
            return null;
        }
    }

    /// <summary>Whether the read gate lets the scan read <paramref name="entry"/>, asked quietly: the scan warns about refusals.</summary>
    private bool MayCount(FileSystemInfo entry)
    {
        if (_readGate is not { } gate)
        {
            return true;
        }

        try
        {
            return gate(new SourceEntry(Recorded(entry.FullName), entry.FullName, entry is DirectoryInfo)) is null;
        }
        catch (Exception ex) when (IsSourceError(ex))
        {
            return false;
        }
    }

    /// <summary><paramref name="report"/> with the counted totals once there are, or saying the count failed; call it holding the lock.</summary>
    private BackupProgress WithTotals(BackupProgress report) =>
        _totals is { } totals ? report with { TotalFiles = totals.Files, TotalBytes = totals.Bytes, CountingFinished = true }
        : _countingFailed ? report with { CountingFailed = true }
        : report;

    /// <summary>
    /// Each source becomes a top-level node named after its last path segment (a drive root after its letter). Its
    /// <see cref="Source.Info"/> is where it is read: through <paramref name="view"/> if it maps the source.
    /// </summary>
    private static List<Source> ResolveSources(IReadOnlyList<string> paths, IReadOnlyDictionary<string, string>? view)
    {
        if (paths.Count == 0)
        {
            throw new RepositoryException(RepositoryError.InvalidSource, "No sources given.");
        }

        var readPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (source, readPath) in view ?? new Dictionary<string, string>())
        {
            readPaths[FullPath(source)] = readPath;
        }

        var sources = new List<Source>();
        foreach (var path in paths)
        {
            var full = FullPath(path);

            // A volume root keeps its separator (C:\), and so does what it maps to: without it a device path names the
            // device, not its root folder.
            var read = readPaths.TryGetValue(full, out var mapped)
                ? Path.EndsInDirectorySeparator(full) ? Path.GetFullPath(mapped).TrimEnd('\\', '/') + Path.DirectorySeparatorChar : FullPath(mapped)
                : full;
            FileSystemInfo info = Directory.Exists(read) ? new DirectoryInfo(read)
                : File.Exists(read) ? new FileInfo(read)
                : throw new RepositoryException(RepositoryError.InvalidSource, $"Source '{path}' does not exist.") { Code = ErrorCodes.SourceMissing, Args = [path] };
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

            sources.Add(new Source(name, full, info));
        }

        return sources;
    }

    /// <summary>
    /// Scans a folder and returns a task for its node, which completes once every child has its IDs and the folder's
    /// tree is stored. The scan does not wait for that, but pauses while <see cref="BackupPipelineOptions.PendingFolders"/>
    /// folders are pending, so memory stays bounded for any number of files.
    /// </summary>
    private async Task<Task<TreeNode?>> ScanDirectoryAsync(string name, DirectoryInfo directory, IChangeSource changes, Walk walk)
    {
        changes = await changes.EnterAsync(name, directory.FullName, walk.Token).ConfigureAwait(false);
        var descriptor = await StoreDescriptorAsync(directory.FullName, walk).ConfigureAwait(false);

        // Folders are never reused from the Parent snapshot, so their streams are read on every run; a folder whose
        // streams cannot be read is still backed up (with a warning), without them.
        var streams = await ReadStreamsAsync(directory.FullName, walk.Writer, walk.Token).ConfigureAwait(false);
        if (!TryReadSource(directory.FullName, CannotListFolder, () => directory.EnumerateFileSystemInfos().ToList(), out var entries))
        {
            entries = [];
        }

        var children = new List<Task<TreeNode?>>();
        foreach (var entry in entries)
        {
            walk.Token.ThrowIfCancellationRequested();
            if (_excludes.IsExcluded(Recorded(entry.FullName)))
            {
                // Never stored, so never carried over from the Parent snapshot either.
                continue;
            }

            if (!MayRead(entry))
            {
                continue;
            }

            if (!TryReadSource(entry.FullName, CannotReadFile, () => fileSystem.Classify(entry.FullName, entry.Attributes), out var kind))
            {
                continue;
            }

            if (kind is EntryKind.Symlink or EntryKind.Junction)
            {
                if (BackupLink(entry, kind) is { } link)
                {
                    children.Add(Task.FromResult<TreeNode?>(link));
                }

                continue;
            }

            // A hydrated placeholder is read like any file: its content is local, so nothing is downloaded. A cloud-only
            // one is read (and so downloaded) only when opted in.
            if (!IsBackedUp(kind))
            {
                WarnSkipped(entry.FullName, kind);
                continue;
            }

            children.Add(entry is DirectoryInfo subdirectory
                ? await ScanDirectoryAsync(entry.Name, subdirectory, changes, walk).ConfigureAwait(false)
                : await ScanFileAsync(entry.Name, (FileInfo)entry, changes, walk).ConfigureAwait(false));
        }

        await walk.PendingFolders.WaitAsync(walk.Token).ConfigureAwait(false);
        return FinishDirectoryAsync(name, directory, children, descriptor, streams, walk);
    }

    /// <summary>Warns that the scan skipped an entry of <paramref name="kind"/>, which it does not back up.</summary>
    private void WarnSkipped(string path, EntryKind kind)
    {
        switch (kind)
        {
            case EntryKind.CloudPlaceholder:
                Warn(path, WarningCodes.SkippedCloudFile, "Skipped a cloud file that is not stored on this PC (backing it up would download it; opt in to cloud-only files to include it).");
                break;
            case EntryKind.Encrypted:
                Warn(path, WarningCodes.SkippedEncryptedFile, "Skipped an EFS-encrypted file (encrypted files are not backed up).");
                break;
            default:
                Warn(path, WarningCodes.SkippedReparsePoint, "Skipped a reparse point that is neither a symlink nor a junction (it is never followed).");
                break;
        }
    }

    private async Task<TreeNode?> FinishDirectoryAsync(
        string name, DirectoryInfo directory, List<Task<TreeNode?>> children, Task<BlobId>? descriptor, List<PendingStream>? streams, Walk walk)
    {
        try
        {
            var nodes = await Task.WhenAll(children).ConfigureAwait(false);
            var subtree = await (await walk.Writer.AddAsync(BlobType.Tree, TreeCodec.Encode([.. nodes.OfType<TreeNode>()])).ConfigureAwait(false)).ConfigureAwait(false);
            Update(() => _dirs++, directory.FullName);

            // Enumeration metadata comes from the parent's directory index, which NTFS updates lazily for folders;
            // re-read it so unchanged folders always produce identical trees.
            directory.Refresh();
            var node = new TreeNode(name, NodeType.Dir)
            {
                Btime = Utc(directory.CreationTimeUtc),
                Mtime = Utc(directory.LastWriteTimeUtc),
                Attributes = (int)directory.Attributes,
                Subtree = subtree,
            };
            return await CompleteNodeAsync(node, descriptor, streams).ConfigureAwait(false);
        }
        finally
        {
            walk.PendingFolders.Release();
        }
    }

    /// <summary>
    /// Reuses the Parent snapshot's content if the change source says the file is unchanged, else queues it for the
    /// readers. The node task completes with <see langword="null"/> (and a warning) if the file cannot be read.
    /// Only reading the source is caught: a failure to write to the repository fails the run.
    /// </summary>
    private async ValueTask<Task<TreeNode?>> ScanFileAsync(string name, FileInfo file, IChangeSource changes, Walk walk)
    {
        walk.Token.ThrowIfCancellationRequested();
        // Metadata is taken before the content: if the file changes while it is read, the next run sees a newer state.
        if (!TryReadSource(file.FullName, CannotReadFile, () => FileState.Read(fileSystem, file.FullName), out var state))
        {
            return Task.FromResult<TreeNode?>(null);
        }

        // Read on every run, also for unchanged files: it is cheap and deduplicates.
        var descriptor = await StoreDescriptorAsync(file.FullName, walk).ConfigureAwait(false);
        if (changes.FindUnchanged(name, state) is { } unchanged)
        {
            // The parent recorded no streams for this file (written before streams were stored): read them, not the content.
            List<PendingStream>? streams = null;
            if (!unchanged.StreamsKnown && (streams = await ReadStreamsAsync(file.FullName, walk.Writer, walk.Token).ConfigureAwait(false)) is null)
            {
                return Task.FromResult<TreeNode?>(null);
            }

            // Streams reused from the Parent snapshot count as reused at their current size, as the count counts them.
            var reusedStreams = unchanged is { StreamsKnown: true, Streams.Count: > 0 } ? StreamBytes(file.FullName) ?? 0 : 0;
            Update(
                () =>
                {
                    _files++;
                    _bytesReused += state.Size + reusedStreams;
                },
                file.FullName);
            var node = FileNode(name, state, unchanged.Content, state.Size) with { Streams = unchanged.StreamsKnown ? unchanged.Streams : null };
            return CompleteNodeAsync(node, descriptor, streams);
        }

        var job = new FileJob(file, new TaskCompletionSource<FileContent?>(TaskCreationOptions.RunContinuationsAsynchronously));
        await walk.Files.WriteAsync(job, walk.Token).ConfigureAwait(false);
        return CompleteFileAsync(name, state, job.Result.Task, descriptor);
    }

    private static async Task<TreeNode?> CompleteFileAsync(string name, FileState state, Task<FileContent?> read, Task<BlobId>? descriptor)
    {
        if (await read.ConfigureAwait(false) is not { } content)
        {
            return null;
        }

        var ids = await Task.WhenAll(content.Chunks).ConfigureAwait(false);
        return await CompleteNodeAsync(FileNode(name, state, ids, content.Size), descriptor, content.Streams).ConfigureAwait(false);
    }

    /// <summary>Gives <paramref name="node"/> its descriptor and the streams read this run (if any) once their blobs have IDs.</summary>
    private static async Task<TreeNode?> CompleteNodeAsync(TreeNode node, Task<BlobId>? descriptor, List<PendingStream>? streams)
    {
        if (descriptor is not null)
        {
            node = node with { SecurityDescriptor = await descriptor.ConfigureAwait(false) };
        }

        if (streams is { Count: > 0 })
        {
            var stored = new List<NodeStream>(streams.Count);
            foreach (var stream in streams)
            {
                stored.Add(new NodeStream(stream.Name, await Task.WhenAll(stream.Chunks).ConfigureAwait(false)));
            }

            node = node with { Streams = stored };
        }

        return node;
    }

    /// <summary>
    /// Reads the entry's named streams and queues their chunks like file content. Returns them (empty when there are
    /// none), or <see langword="null"/> with a warning when they cannot be listed or read. A stream whose name cannot be
    /// stored (docs/format.md §10) is skipped with a warning.
    /// </summary>
    private async Task<List<PendingStream>?> ReadStreamsAsync(string path, BlobWriter writer, CancellationToken token)
    {
        if (!TryReadSource(path, CannotReadStreams, () => fileSystem.ListStreams(path), out var names))
        {
            return null;
        }

        var streams = new List<PendingStream>(names.Count);
        foreach (var name in names)
        {
            if (!TreeCodec.IsSafeStreamName(name))
            {
                Warn(path, WarningCodes.SkippedStreamName, $"Skipped the alternate data stream '{name}': its name cannot be stored.", name);
                continue;
            }

            if (await ChunkAsync(path, $"Cannot read the alternate data stream '{name}'", () => fileSystem.OpenStream(path, name), writer, token).ConfigureAwait(false)
                is not { } chunks)
            {
                return null;
            }

            streams.Add(new PendingStream(name, chunks.Chunks));
        }

        return streams;
    }

    /// <summary>
    /// Reads the entry's security descriptor and queues it as a data blob, once per distinct descriptor this run.
    /// Returns its pending ID, or <see langword="null"/> when the platform has none or it cannot be read (a warning; the
    /// entry is still backed up, without it).
    /// </summary>
    private async ValueTask<Task<BlobId>?> StoreDescriptorAsync(string path, Walk walk)
    {
        if (!TryReadSource(path, CannotReadDescriptor, () => fileSystem.ReadSecurityDescriptor(path), out var descriptor) || descriptor is null)
        {
            return null;
        }

        var key = Convert.ToBase64String(descriptor);
        if (_descriptors.TryGetValue(key, out var stored))
        {
            return stored;
        }

        if (_descriptors.Count >= DescriptorCacheSize)
        {
            _descriptors.Clear();
        }

        var id = await walk.Writer.AddAsync(BlobType.Data, descriptor).ConfigureAwait(false);
        _descriptors.Add(key, id);
        return id;
    }

    private static TreeNode FileNode(string name, FileState state, IReadOnlyList<BlobId> content, long size) =>
        new(name, NodeType.File)
        {
            Size = size,
            Btime = state.Btime,
            Mtime = state.Mtime,
            Ctime = state.Ctime,
            Attributes = (int)state.Attributes,
            FileId = state.FileId,
            Content = content,
        };

    /// <summary>Read+chunk stage worker. Drains the queue even after a failure, so no file node waits forever.</summary>
    private async Task ReadFilesAsync(ChannelReader<FileJob> files, BlobWriter writer, PipelineScope scope, CancellationToken token)
    {
        await foreach (var job in files.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            try
            {
                token.ThrowIfCancellationRequested();
                job.Result.TrySetResult(await ReadFileAsync(job.File, writer, token).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                job.Result.TrySetCanceled(CancellationToken.None);
                scope.Fail(ex);
            }
        }
    }

    /// <summary>
    /// Reads the file's content, then its named streams. A file whose content or streams cannot be read is left out
    /// (<see langword="null"/>, with a warning): stored without its streams, a later run would reuse it as complete.
    /// </summary>
    private async Task<FileContent?> ReadFileAsync(FileInfo file, BlobWriter writer, CancellationToken token)
    {
        var content = await ChunkAsync(
            file.FullName,
            CannotReadFile,
            () => fileSystem.OpenRead(file.FullName),
            writer,
            token).ConfigureAwait(false);
        if (content is null || await ReadStreamsAsync(file.FullName, writer, token).ConfigureAwait(false) is not { } streams)
        {
            return null;
        }

        Update(() => _files++, file.FullName);
        return new FileContent(content.Value.Chunks, content.Value.Size, streams);
    }

    /// <summary>
    /// Chunks what <paramref name="open"/> opens and queues every chunk as a data blob. Returns the pending chunk IDs and
    /// the size, or <see langword="null"/> with a warning (<paramref name="what"/> plus the error) when it cannot be read.
    /// </summary>
    private async Task<(List<Task<BlobId>> Chunks, long Size)?> ChunkAsync(string path, string what, Func<Stream> open, BlobWriter writer, CancellationToken token)
    {
        var content = new List<Task<BlobId>>();
        long size = 0;
        if (!TryReadSource(path, what, open, out var stream))
        {
            return null;
        }

        await using (stream.ConfigureAwait(false))
        {
            var chunks = chunker.ChunkAsync(stream, token).GetAsyncEnumerator(token);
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
                    catch (Exception ex) when (IsSourceError(ex))
                    {
                        WarnSourceError(path, what, ex);
                        return null;
                    }

                    var length = chunks.Current.Length;
                    content.Add(await writer.AddAsync(BlobType.Data, chunks.Current).ConfigureAwait(false));
                    size += length;
                    Update(() => _bytesRead += length, path);
                }
            }
        }

        return (content, size);
    }

    /// <summary>
    /// Records a symlink or junction as a link node; it is never followed. Other reparse points are skipped with a warning.
    /// </summary>
    private TreeNode? BackupLink(FileSystemInfo entry, EntryKind kind)
    {
        if (!TryReadSource(entry.FullName, CannotReadLink, () => entry.LinkTarget, out var target))
        {
            return null;
        }

        if (string.IsNullOrEmpty(target))
        {
            Warn(entry.FullName, WarningCodes.SkippedReparsePoint, "Skipped a reparse point that is neither a symlink nor a junction (it is never followed).");
            return null;
        }

        // The metadata is read from the link itself (never its target), like change detection does for files.
        if (!TryReadSource(entry.FullName, CannotReadLink, () => FileState.Read(fileSystem, entry.FullName), out var state))
        {
            return null;
        }

        // Links have no content, so they are never reused from the Parent snapshot: they are always recorded afresh.
        return new TreeNode(entry.Name, kind == EntryKind.Symlink ? NodeType.Symlink : NodeType.Junction)
        {
            Btime = state.Btime,
            Mtime = state.Mtime,
            Attributes = (int)state.Attributes,
            LinkTarget = target,
            Relative = kind == EntryKind.Symlink && !Path.IsPathFullyQualified(target) ? true : null,
        };
    }

    /// <summary>Changes the counters and reports them, serialized so reports never go backwards.</summary>
    private void Update(Action change, string currentPath)
    {
        lock (_lock)
        {
            change();
            _lastProgress = WithTotals(new BackupProgress(_files, _dirs, _bytesRead, _bytesReused, Recorded(currentPath))
            {
                BytesAdded = _writer?.BytesAdded ?? 0,
            });
            progress?.Report(_lastProgress);
        }
    }

    /// <summary>Reports the last progress again with the final bytes added (and the totals), once the packs and index are written.</summary>
    private void ReportBytesAdded(long bytesAdded)
    {
        lock (_lock)
        {
            if (_lastProgress is { } last && WithTotals(last with { BytesAdded = bytesAdded }) is var final && final != last)
            {
                _lastProgress = final;
                progress?.Report(_lastProgress);
            }
        }
    }

    /// <summary>
    /// Asks <see cref="BackupRequest.ReadGate"/> whether the entry may be read. A refusal is a warning with its reason;
    /// a gate that cannot answer (the entry cannot be inspected) is a warning too, and the entry is skipped either way.
    /// </summary>
    private bool MayRead(FileSystemInfo entry)
    {
        if (_readGate is not { } gate)
        {
            return true;
        }

        var path = Recorded(entry.FullName);
        if (!TryReadSource(entry.FullName, CannotReadFile, () => gate(new SourceEntry(path, entry.FullName, entry is DirectoryInfo)), out var refusal))
        {
            return false;
        }

        if (refusal is not null)
        {
            Warn(refusal with { Path = path });
            return false;
        }

        return true;
    }

    /// <summary>
    /// The original path of <paramref name="path"/>, a path the run reads: the same path for a live source, else
    /// rebased from where a source is read (through the source view) onto where it is recorded.
    /// </summary>
    private string Recorded(string path)
    {
        foreach (var source in _mapped)
        {
            var read = source.Info.FullName;
            if (!path.StartsWith(read, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = path.AsSpan(read.Length);
            if (rest.IsEmpty)
            {
                return source.Path;
            }

            if (Path.EndsInDirectorySeparator(read) || rest[0] is '\\' or '/')
            {
                return Path.Join(source.Path.AsSpan(), rest.TrimStart(['\\', '/']));
            }
        }

        return path;
    }

    /// <summary>Replaces every read path in an error message by the original path, so no view path ever shows.</summary>
    private string RecordedMessage(string message)
    {
        foreach (var source in _mapped)
        {
            message = message.Replace(
                Path.TrimEndingDirectorySeparator(source.Info.FullName),
                Path.TrimEndingDirectorySeparator(source.Path),
                StringComparison.OrdinalIgnoreCase);
        }

        return message;
    }

    /// <summary>
    /// Runs <paramref name="read"/> against the sources. A source that cannot be read becomes a warning
    /// (<paramref name="what"/> plus the error) and returns <see langword="false"/>; the run carries on without it.
    /// </summary>
    private bool TryReadSource<T>(string path, string what, Func<T> read, [MaybeNullWhen(false)] out T value)
    {
        try
        {
            value = read();
            return true;
        }
        catch (Exception ex) when (IsSourceError(ex))
        {
            WarnSourceError(path, what, ex);
            value = default;
            return false;
        }
    }

    private static bool IsSourceError(Exception ex) => ex is IOException or UnauthorizedAccessException;

    private void WarnSourceError(string path, string what, Exception ex)
    {
        var error = RecordedMessage(ex.Message);
        Warn(path, SourceErrorCode(what), $"{what}: {error}", error);
    }

    private static string SourceErrorCode(string what) => what switch
    {
        CannotListFolder => WarningCodes.CannotListFolder,
        CannotReadLink => WarningCodes.CannotReadLink,
        CannotReadDescriptor => WarningCodes.CannotReadDescriptor,
        CannotReadStreams => WarningCodes.CannotReadStreams,
        _ => WarningCodes.CannotReadFile,
    };

    /// <summary>Records a warning; <paramref name="path"/> may be a path the run reads, and is recorded as the original path.</summary>
    private void Warn(string? path, string code, string message, params string[] args) =>
        Warn(new RunWarning(path, code, message, args));

    /// <summary>Records <paramref name="warning"/>, its path (one the run may read) recorded as the original path.</summary>
    private void Warn(RunWarning warning)
    {
        var recorded = warning with { Path = warning.Path is null ? null : Recorded(warning.Path) };
        lock (_lock)
        {
            _warnings.Add(recorded);
        }
    }

    private static string FullPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static DateTimeOffset Utc(DateTime utc) => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

    /// <summary>A source: its top-level name, its original full path (recorded) and where it is read (<see cref="Info"/>).</summary>
    private sealed record Source(string Name, string Path, FileSystemInfo Info);

    /// <summary>What the scan stage works with: the writer, the readers' queue, the folder throttle and the pipeline token.</summary>
    private sealed record Walk(BlobWriter Writer, ChannelWriter<FileJob> Files, SemaphoreSlim PendingFolders, CancellationToken Token);

    /// <summary>A file the readers must read and chunk; completes with its chunk IDs (still pending) and size, or null if unreadable.</summary>
    private sealed record FileJob(FileInfo File, TaskCompletionSource<FileContent?> Result);

    private sealed record FileContent(IReadOnlyList<Task<BlobId>> Chunks, long Size, List<PendingStream> Streams);

    /// <summary>A named stream read this run, with its chunk IDs still pending.</summary>
    private sealed record PendingStream(string Name, IReadOnlyList<Task<BlobId>> Chunks);
}
