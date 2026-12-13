using System.Diagnostics;

using ShadowBackup.Compression;
using ShadowBackup.Crypto;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Storage;

namespace ShadowBackup.Runs;

/// <summary>
/// Verify (docs/format.md §13.4). Strictly read-only: it only lists, gets and range-gets. It never stops at the first
/// problem; damaged blobs are traced back to the snapshots and files that reference them.
/// </summary>
internal sealed class VerifyRun(IStorageBackend backend, RepositoryKeys keys, ICompressor compressor, IProgress<VerifyProgress>? progress)
{
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly List<ProblemBuilder> _problems = [];
    private readonly Dictionary<string, ProblemBuilder> _problemsBySubject = new(StringComparer.Ordinal);

    /// <summary>Blobs known to be unreadable, with the problem that explains why.</summary>
    private readonly Dictionary<BlobId, ProblemBuilder> _damagedBlobs = [];

    private readonly Dictionary<BlobId, IReadOnlyList<TreeNode>> _trees = [];
    private RepositoryIndex _index = new();
    private BlobReader? _reader;
    private int _snapshots;
    private int _indexFiles;
    private int _packs;
    private int _packsDataRead;
    private long _blobsRead;
    private int _unreferencedPacks;
    private long _bytesTotal;
    private long _bytesDone;
    private bool _readsData;
    private bool _readsSample;

    public async Task<VerifyResult> RunAsync(VerifyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.ReadDataSubset, nameof(request));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.ReadDataSubset, 1.0, nameof(request));
        _readsData = request.ReadData;
        _readsSample = request.ReadData && request.ReadDataSubset < 1.0;

        await VerifyKeyFilesAsync(cancellationToken).ConfigureAwait(false);
        await LoadIndexAsync(cancellationToken).ConfigureAwait(false);
        await VerifyPacksAsync(request, cancellationToken).ConfigureAwait(false);
        _reader = new BlobReader(backend, keys, compressor, _index);
        await VerifySnapshotsAsync(cancellationToken).ConfigureAwait(false);
        Report();

        return Result(_problems.Count == 0 ? RunOutcome.Succeeded : RunOutcome.Failed, error: null);
    }

    /// <summary>The result with what was checked and found so far: at the end, or when the run is cancelled or fails.</summary>
    public VerifyResult Result(RunOutcome outcome, string? error)
    {
        var summary = new VerifySummary(_snapshots, _indexFiles, _packs, _packsDataRead, _blobsRead, _unreferencedPacks, _stopwatch.Elapsed);
        return new VerifyResult(outcome, [.. _problems.Select(problem => problem.Build())], summary, []) { Error = error };
    }

    private void Report() => progress?.Report(new VerifyProgress(_index.Packs.Count, _packs, _snapshots)
    {
        BytesTotal = _bytesTotal,
        BytesDone = _bytesDone,
        Problems = _problems.Count,
        ReadsData = _readsData,
        ReadsSample = _readsSample,
    });

    /// <summary>A pack's size as its index entries place its blobs (the end of its last blob); its header is not counted.</summary>
    private static long IndexedSize(IEnumerable<IndexBlob> entries) => entries.Select(entry => entry.Offset + entry.Length).DefaultIfEmpty(0).Max();

    private async Task VerifyKeyFilesAsync(CancellationToken cancellationToken)
    {
        await foreach (var name in backend.ListAsync(RepositoryLayout.KeysPrefix, cancellationToken).ConfigureAwait(false))
        {
            var stored = await GetContentAddressedAsync(name, RepositoryLayout.KeysPrefix, cancellationToken).ConfigureAwait(false);
            try
            {
                KeyFile.Parse(name, stored);
            }
            catch (RepositoryException ex) when (ex.Error == RepositoryError.Corrupt)
            {
                Problem(name, ex.Message);
            }
        }
    }

    private async Task LoadIndexAsync(CancellationToken cancellationToken)
    {
        var documents = new Dictionary<string, IndexDocument>(StringComparer.Ordinal);
        await foreach (var name in backend.ListAsync(RepositoryLayout.IndexPrefix, cancellationToken).ConfigureAwait(false))
        {
            _indexFiles++;
            var stored = await GetContentAddressedAsync(name, RepositoryLayout.IndexPrefix, cancellationToken).ConfigureAwait(false);
            try
            {
                documents[name[RepositoryLayout.IndexPrefix.Length..]] =
                    SealedDocument.Open(name, keys.EncKey, ObjectType.Index, stored, FormatJson.Default.IndexDocument, compressor);
            }
            catch (RepositoryException ex) when (ex.Error == RepositoryError.Corrupt)
            {
                Problem(name, "cannot be read; the packs it lists may be unreachable: " + ex.Message);
            }
        }

        _index = RepositoryIndex.FromDocuments(documents);
    }

    private async Task VerifyPacksAsync(VerifyRequest request, CancellationToken cancellationToken)
    {
        var listed = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var name in backend.ListAsync(RepositoryLayout.DataPrefix, cancellationToken).ConfigureAwait(false))
        {
            var id = name[(name.LastIndexOf('/') + 1)..];
            if (!IsContentId(id) || name != RepositoryLayout.PackName(id))
            {
                Problem(name, "is not a pack name");
            }
            else if (!_index.Packs.ContainsKey(id))
            {
                _unreferencedPacks++;
            }
            else
            {
                listed.Add(id);
            }
        }

        var indexed = _index.Packs.Keys.Order(StringComparer.Ordinal).ToList();
        var sampled = request.ReadData ? Sample(indexed, request.ReadDataSubset) : [];

        // Bytes count the packs whose data is read for a data verify (the sample), else every pack (each is still
        // downloaded whole to check its hash). A pack outside the sample whose hash fails is read in full but not counted,
        // so done never passes the total.
        bool Measured(string id) => !request.ReadData || sampled.Contains(id);
        _bytesTotal = indexed.Where(Measured).Sum(id => IndexedSize(_index.Packs[id]));
        Report();
        foreach (var id in indexed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = RepositoryLayout.PackName(id);
            var entries = Distinct(_index.Packs[id]);
            _packs++;
            if (Measured(id))
            {
                _bytesDone += IndexedSize(_index.Packs[id]);
            }

            if (!listed.Contains(id))
            {
                var missing = Problem(name, "is missing, but the index lists it");
                MarkDamaged(entries, missing);
                Report();
                continue;
            }

            var pack = await backend.GetAsync(name, cancellationToken).ConfigureAwait(false);
            var hashMatches = RepositoryLayout.ContentId(pack) == id;
            if (!hashMatches)
            {
                Problem(name, "does not match its content hash (SHA-256)");
            }

            VerifyHeader(name, pack, entries);

            // A pack whose hash does not match is read in full regardless of sampling, to find which blobs are damaged.
            if (sampled.Contains(id) || !hashMatches)
            {
                VerifyBlobs(name, pack, entries);
            }

            Report();
        }
    }

    private void VerifyHeader(string name, byte[] pack, IReadOnlyList<IndexBlob> entries)
    {
        var header = PackReader.TryReadHeader(keys.EncKey, pack);
        if (header is null)
        {
            Problem(name, "has a damaged header");
            return;
        }

        var headerEntries = header.ToHashSet();
        var disagreeing = entries.Where(entry => !headerEntries.Contains(entry)).ToList();
        if (disagreeing.Count > 0)
        {
            Problem(name, $"and the index disagree about {disagreeing.Count} blob(s)");
        }
    }

    private void VerifyBlobs(string name, byte[] pack, IReadOnlyList<IndexBlob> entries)
    {
        var damaged = new List<IndexBlob>();
        foreach (var entry in entries)
        {
            _blobsRead++;
            try
            {
                if (entry.Offset < 0 || entry.Length < 0 || entry.Offset + entry.Length > pack.Length)
                {
                    throw new RepositoryException(RepositoryError.Corrupt, $"Blob {entry.Id} lies outside the pack.");
                }

                BlobReader.Open(keys, compressor, entry.Id, entry, pack.AsSpan((int)entry.Offset, entry.Length));
            }
            catch (RepositoryException ex) when (ex.Error == RepositoryError.Corrupt)
            {
                damaged.Add(entry);
            }
        }

        _packsDataRead++;
        if (damaged.Count > 0)
        {
            MarkDamaged(damaged, Problem(name, $"has {damaged.Count} blob(s) that fail authentication or do not match their Blob ID"));
        }
    }

    private async Task VerifySnapshotsAsync(CancellationToken cancellationToken)
    {
        await foreach (var name in backend.ListAsync(RepositoryLayout.SnapshotsPrefix, cancellationToken).ConfigureAwait(false))
        {
            _snapshots++;
            var id = name[RepositoryLayout.SnapshotsPrefix.Length..];
            var stored = await GetContentAddressedAsync(name, RepositoryLayout.SnapshotsPrefix, cancellationToken).ConfigureAwait(false);
            SnapshotDocument snapshot;
            try
            {
                snapshot = SealedDocument.Open(name, keys.EncKey, ObjectType.Snapshot, stored, FormatJson.Default.SnapshotDocument);
            }
            catch (RepositoryException ex) when (ex.Error == RepositoryError.Corrupt)
            {
                Problem(name, "cannot be read: " + ex.Message).Affect(id, null);
                continue;
            }

            await VerifyTreeAsync(id, snapshot.Tree, null, cancellationToken).ConfigureAwait(false);
            Report();
        }
    }

    private async Task VerifyTreeAsync(string snapshotId, BlobId treeId, string? path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var nodes = await ReadTreeAsync(treeId, cancellationToken).ConfigureAwait(false);
        if (nodes is null)
        {
            _damagedBlobs[treeId].Affect(snapshotId, path);
            return;
        }

        foreach (var node in nodes)
        {
            var nodePath = path is null ? node.Name : Path.Join(path, node.Name);
            switch (node.Type)
            {
                case NodeType.Dir when node.Subtree is { } subtree:
                    CheckDataBlobs(snapshotId, node, nodePath);
                    await VerifyTreeAsync(snapshotId, subtree, nodePath, cancellationToken).ConfigureAwait(false);
                    break;
                case NodeType.File when node.Content is not null:
                    CheckDataBlobs(snapshotId, node, nodePath);
                    break;
                case NodeType.Symlink or NodeType.Junction:
                    // A link records only its target (docs/format.md §10): it references no blobs.
                    break;
                case NodeType.Unknown:
                    Problem($"blob {treeId}", $"holds node '{node.Name}', which cannot be verified: {TreeCodec.UnknownTypeMessage(node)}").Affect(snapshotId, nodePath);
                    break;
                default:
                    Problem($"blob {treeId}", $"holds node '{node.Name}' without its content").Affect(snapshotId, nodePath);
                    break;
            }
        }
    }

    /// <summary>Checks the data blobs a node references: its content, security descriptor and streams.</summary>
    private void CheckDataBlobs(string snapshotId, TreeNode node, string nodePath)
    {
        foreach (var blobId in TreeCodec.DataBlobs(node))
        {
            if (CheckReferenced(blobId, BlobType.Data) is { } problem)
            {
                problem.Affect(snapshotId, nodePath);
            }
        }
    }

    /// <summary>Reads and caches a tree; <see langword="null"/> (with its problem recorded) if it cannot be read.</summary>
    private async Task<IReadOnlyList<TreeNode>?> ReadTreeAsync(BlobId treeId, CancellationToken cancellationToken)
    {
        if (_trees.TryGetValue(treeId, out var cached))
        {
            return cached;
        }

        if (CheckReferenced(treeId, BlobType.Tree) is not null)
        {
            return null;
        }

        try
        {
            var plaintext = await _reader!.ReadAsync(treeId, BlobType.Tree, cancellationToken).ConfigureAwait(false);
            _blobsRead++;
            var nodes = TreeCodec.Decode(treeId, plaintext);
            _trees[treeId] = nodes;
            return nodes;
        }
        catch (RepositoryException ex) when (ex.Error == RepositoryError.Corrupt)
        {
            _damagedBlobs[treeId] = Problem($"blob {treeId}", ex.Message);
            return null;
        }
    }

    /// <summary>Returns the problem that makes a referenced blob unreadable, or <see langword="null"/> if none is known.</summary>
    private ProblemBuilder? CheckReferenced(BlobId id, BlobType type)
    {
        if (_damagedBlobs.TryGetValue(id, out var problem))
        {
            return problem;
        }

        if (!_index.TryGet(id, out var location) || location.Blob.Type != type)
        {
            problem = Problem($"blob {id}", $"is referenced as a {type.ToString().ToLowerInvariant()} blob but is not in the index");
            _damagedBlobs[id] = problem;
            return problem;
        }

        return null;
    }

    /// <summary>Gets a content-addressed file and records a problem if its name is not the SHA-256 of its contents.</summary>
    private async Task<byte[]> GetContentAddressedAsync(string name, string prefix, CancellationToken cancellationToken)
    {
        var stored = await backend.GetAsync(name, cancellationToken).ConfigureAwait(false);
        var id = name[prefix.Length..];
        if (!IsContentId(id) || RepositoryLayout.ContentId(stored) != id)
        {
            Problem(name, "does not match its content hash (SHA-256)");
        }

        return stored;
    }

    private void MarkDamaged(IEnumerable<IndexBlob> entries, ProblemBuilder problem)
    {
        foreach (var entry in entries)
        {
            _damagedBlobs.TryAdd(entry.Id, problem);
        }
    }

    private ProblemBuilder Problem(string subject, string message)
    {
        if (_problemsBySubject.TryGetValue(subject, out var problem))
        {
            problem.Messages.Add(message);
            return problem;
        }

        problem = new ProblemBuilder(subject);
        problem.Messages.Add(message);
        _problems.Add(problem);
        _problemsBySubject[subject] = problem;
        return problem;
    }

    private static List<IndexBlob> Distinct(List<IndexBlob> entries) => [.. entries.Distinct()];

    private static HashSet<string> Sample(List<string> packIds, double share)
    {
        var count = (int)Math.Ceiling(packIds.Count * share);
        var shuffled = packIds.ToArray();
        Random.Shared.Shuffle(shuffled);
        return shuffled.Take(count).ToHashSet(StringComparer.Ordinal);
    }

    private static bool IsContentId(string id) =>
        id.Length == 64 && id.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    private sealed class ProblemBuilder(string subject)
    {
        private readonly List<VerifyAffected> _affected = [];
        private readonly HashSet<VerifyAffected> _seen = [];

        public List<string> Messages { get; } = [];

        public void Affect(string snapshotId, string? path)
        {
            var affected = new VerifyAffected(snapshotId, path);
            if (_seen.Add(affected))
            {
                _affected.Add(affected);
            }
        }

        public VerifyProblem Build() => new(subject, string.Join("; ", Messages.Distinct(StringComparer.Ordinal)), [.. _affected]);
    }
}
