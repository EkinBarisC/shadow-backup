using System.Diagnostics;

using ShadowBackup.Compression;
using ShadowBackup.Crypto;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Snapshots;
using ShadowBackup.Storage;

namespace ShadowBackup.Runs;

/// <summary>
/// Prune (docs/format.md §13.3): mark, plan, repack, reindex, delete. The caller holds the exclusive lock (except for a
/// dry run, which stops after planning). Nothing is deleted until the new index file that supersedes every old one is
/// durable, and anything that cannot be read while marking or repacking aborts the run before that point.
/// </summary>
internal sealed class PruneRun(IStorageBackend backend, RepositoryKeys keys, ICompressor compressor, int packTargetSize, IProgress<PruneProgress>? progress)
{
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

    /// <summary>A pack's encrypted header envelope and trailing length, on top of its blob envelopes (docs/format.md §8).</summary>
    private static long PackOverhead(int blobs) => Envelope.Overhead + ((long)blobs * PackBuilder.HeaderEntrySize) + 4;

    /// <summary>
    /// The result of a prune that did not finish (Failed or Cancelled). The protocol makes that safe: the next prune
    /// finishes the job. The summary counts are zero because the plan was not carried out.
    /// </summary>
    public PruneResult Ended(RunOutcome outcome, bool dryRun, string? error) =>
        new(outcome, new PruneSummary(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, _stopwatch.Elapsed), dryRun, []) { Error = error };

    public async Task<PruneResult> RunAsync(PruneRequest request, CancellationToken cancellationToken)
    {

        var documents = await LoadIndexFilesAsync(cancellationToken).ConfigureAwait(false);
        var index = RepositoryIndex.FromDocuments(documents);
        var (listed, unreferenced, packCount) = await ListPacksAsync(index, cancellationToken).ConfigureAwait(false);

        // 1. Mark.
        var snapshots = await new SnapshotStore(backend, keys).ReadAllAsync(cancellationToken).ConfigureAwait(false);
        var used = await MarkAsync(snapshots.Select(s => s.Snapshot.Tree), index, cancellationToken).ConfigureAwait(false);

        // 2. Plan.
        progress?.Report(new PruneProgress(PrunePhase.Plan, 0, null));
        var plan = Plan(index, listed, used, request.WasteThreshold);
        var superseded = documents.Values.SelectMany(d => d.Supersedes).ToHashSet(StringComparer.Ordinal);
        var nothingToDo = plan.Deleted.Count == 0
            && plan.Repacked.Count == 0
            && unreferenced.Count == 0
            && index.Packs.Keys.All(listed.Contains)
            && !documents.Keys.Any(superseded.Contains);

        if (!request.DryRun && !nothingToDo)
        {
            // 3. Repack. New packs that a crash leaves behind are unreferenced and removed by the next prune.
            var written = await RepackAsync(plan.NewPacks, cancellationToken).ConfigureAwait(false);

            // 4. Reindex: one file, so the old ones are superseded all at once or not at all.
            progress?.Report(new PruneProgress(PrunePhase.Reindex, 0, null));
            var live = plan.Kept
                .Select(id => new IndexPack(id, [.. index.Packs[id].DistinctBy(blob => blob.Id)]))
                .Concat(written)
                .ToList();
            var document = new IndexDocument([.. documents.Keys.Order(StringComparer.Ordinal)], live);
            var stored = SealedDocument.Seal(keys.EncKey, ObjectType.Index, document, FormatJson.Default.IndexDocument, compressor);
            var newIndex = RepositoryLayout.ContentId(stored);
            await backend.PutIfAbsentAsync(RepositoryLayout.IndexName(newIndex), stored, cancellationToken).ConfigureAwait(false);

            // 5. Delete: old index files first, then the packs only they referenced.
            List<string> deletions =
            [
                .. documents.Keys.Where(id => id != newIndex).Select(RepositoryLayout.IndexName),
                .. plan.Deleted.Concat(plan.Repacked).Select(RepositoryLayout.PackName),
                .. unreferenced,
            ];
            for (var i = 0; i < deletions.Count; i++)
            {
                await backend.DeleteAsync(deletions[i], cancellationToken).ConfigureAwait(false);
                progress?.Report(new PruneProgress(PrunePhase.Delete, i + 1, deletions.Count));
            }
        }

        var summary = new PruneSummary(
            Snapshots: snapshots.Count,
            Packs: packCount,
            PacksDeleted: plan.Deleted.Count,
            PacksRepacked: plan.Repacked.Count,
            PacksWritten: plan.NewPacks.Count,
            UnreferencedPacksDeleted: unreferenced.Count,
            IndexFilesDeleted: nothingToDo ? 0 : documents.Count,
            BlobsUnused: plan.BlobsUnused,
            BytesRepacked: plan.NewPacks.Sum(pack => pack.Sum(blob => (long)blob.Blob.Length)),
            BytesFreed: plan.BytesRemoved - plan.NewPacks.Sum(pack => pack.Sum(blob => (long)blob.Blob.Length) + PackOverhead(pack.Count)),
            Duration: _stopwatch.Elapsed);
        return new PruneResult(RunOutcome.Succeeded, summary, request.DryRun, []);
    }

    private async Task<Dictionary<string, IndexDocument>> LoadIndexFilesAsync(CancellationToken cancellationToken)
    {
        var documents = new Dictionary<string, IndexDocument>(StringComparer.Ordinal);
        await foreach (var name in backend.ListAsync(RepositoryLayout.IndexPrefix, cancellationToken).ConfigureAwait(false))
        {
            var stored = await backend.GetAsync(name, cancellationToken).ConfigureAwait(false);
            documents[name[RepositoryLayout.IndexPrefix.Length..]] =
                SealedDocument.Open(name, keys.EncKey, ObjectType.Index, stored, FormatJson.Default.IndexDocument, compressor);
        }

        return documents;
    }

    /// <summary>Indexed packs that exist, the names of packs no index lists, and the number of packs found.</summary>
    private async Task<(HashSet<string> Listed, List<string> Unreferenced, int Count)> ListPacksAsync(RepositoryIndex index, CancellationToken cancellationToken)
    {
        var listed = new HashSet<string>(StringComparer.Ordinal);
        var unreferenced = new List<string>();
        var count = 0;
        await foreach (var name in backend.ListAsync(RepositoryLayout.DataPrefix, cancellationToken).ConfigureAwait(false))
        {
            var id = name[(name.LastIndexOf('/') + 1)..];
            if (!IsContentId(id) || name != RepositoryLayout.PackName(id))
            {
                continue; // Not something this program wrote; never delete it.
            }

            count++;
            if (index.Packs.ContainsKey(id))
            {
                listed.Add(id);
            }
            else
            {
                unreferenced.Add(name);
            }
        }

        return (listed, unreferenced, count);
    }

    /// <summary>Every blob reachable from the snapshots' root trees. A tree that cannot be read aborts the prune.</summary>
    private async Task<HashSet<BlobId>> MarkAsync(IEnumerable<BlobId> roots, RepositoryIndex index, CancellationToken cancellationToken)
    {
        var reader = new BlobReader(backend, keys, compressor, index);
        var used = new HashSet<BlobId>();
        var pending = new Stack<BlobId>();
        foreach (var root in roots)
        {
            if (used.Add(root))
            {
                pending.Push(root);
            }
        }

        var read = 0;
        while (pending.TryPop(out var tree))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nodes = TreeCodec.Decode(tree, await reader.ReadAsync(tree, BlobType.Tree, cancellationToken).ConfigureAwait(false));
            progress?.Report(new PruneProgress(PrunePhase.Mark, ++read, null));
            foreach (var node in nodes)
            {
                if (node.Type == NodeType.Unknown)
                {
                    // Its data could be referenced by properties this version cannot read: deleting anything might lose it.
                    throw new RepositoryException(
                        RepositoryError.UnsupportedFormat,
                        $"Tree {tree} holds node '{node.Name}': {TreeCodec.UnknownTypeMessage(node)} Nothing was pruned; use a newer version to prune this repository.");
                }

                if (node.Subtree is { } subtree && used.Add(subtree))
                {
                    pending.Push(subtree);
                }

                foreach (var blob in TreeCodec.DataBlobs(node))
                {
                    used.Add(blob);
                }

                // A later v1 writer's property may reference blobs (docs/format.md §15): keep every indexed one, and walk
                // trees among them. A string that only looks like a Blob ID costs nothing.
                foreach (var blob in node.UnknownReferences ?? [])
                {
                    if (index.TryGet(blob, out var location) && used.Add(blob) && location.Blob.Type == BlobType.Tree)
                    {
                        pending.Push(blob);
                    }
                }
            }
        }

        return used;
    }

    private PrunePlan Plan(RepositoryIndex index, HashSet<string> listed, HashSet<BlobId> used, double wasteThreshold)
    {
        // Each used blob is kept in exactly one existing pack: where the index finds it, else any other copy.
        var owner = new Dictionary<BlobId, string>();
        foreach (var id in used)
        {
            if (index.TryGet(id, out var location) && listed.Contains(location.PackId))
            {
                owner[id] = location.PackId;
            }
        }

        foreach (var packId in listed.Order(StringComparer.Ordinal))
        {
            foreach (var blob in index.Packs[packId])
            {
                if (used.Contains(blob.Id))
                {
                    owner.TryAdd(blob.Id, packId);
                }
            }
        }

        if (owner.Count != used.Count)
        {
            throw new RepositoryException(
                RepositoryError.Corrupt,
                $"Blob {used.First(id => !owner.ContainsKey(id))} is referenced by a snapshot but stored in no existing pack. Nothing was pruned; run verify to find the damage.");
        }

        var plan = new PrunePlan();
        var toCopy = new List<(string PackId, IndexBlob Blob)>();
        foreach (var packId in listed.Order(StringComparer.Ordinal))
        {
            var entries = index.Packs[packId].DistinctBy(blob => blob.Id).ToList();
            var owned = entries.Where(blob => owner.GetValueOrDefault(blob.Id) == packId).ToList();
            var blobBytes = entries.Sum(blob => (long)blob.Length);
            var usedBytes = owned.Sum(blob => (long)blob.Length);
            plan.BlobsUnused += entries.Count - owned.Count;
            if (owned.Count == 0)
            {
                plan.Deleted.Add(packId);
                plan.BytesRemoved += blobBytes + PackOverhead(entries.Count);
            }
            else if (blobBytes - usedBytes > wasteThreshold * blobBytes)
            {
                plan.Repacked.Add(packId);
                plan.BytesRemoved += blobBytes + PackOverhead(entries.Count);
                toCopy.AddRange(owned.OrderBy(blob => blob.Offset).Select(blob => (packId, blob)));
            }
            else
            {
                plan.Kept.Add(packId);
            }
        }

        // Lay out the new packs the way PackBuilder fills them, one blob type per pack, so a dry run reports exact sizes.
        foreach (var group in toCopy.GroupBy(item => item.Blob.Type).OrderBy(group => group.Key))
        {
            var current = new List<(string PackId, IndexBlob Blob)>();
            long length = 0;
            foreach (var item in group)
            {
                current.Add(item);
                length += item.Blob.Length;
                if (length >= packTargetSize)
                {
                    plan.NewPacks.Add(current);
                    current = [];
                    length = 0;
                }
            }

            if (current.Count > 0)
            {
                plan.NewPacks.Add(current);
            }
        }

        return plan;
    }

    /// <summary>Copies blob envelopes as they are into new packs, authenticating each one first.</summary>
    private async Task<List<IndexPack>> RepackAsync(List<List<(string PackId, IndexBlob Blob)>> layout, CancellationToken cancellationToken)
    {
        var written = new List<IndexPack>(layout.Count);
        string? cachedId = null;
        byte[] cached = [];
        foreach (var blobs in layout)
        {
            var builder = new PackBuilder(blobs[0].Blob.Type);
            foreach (var (packId, blob) in blobs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (cachedId != packId)
                {
                    cached = await backend.GetAsync(RepositoryLayout.PackName(packId), cancellationToken).ConfigureAwait(false);
                    cachedId = packId;
                }

                if (blob.Offset + blob.Length > cached.Length)
                {
                    throw new RepositoryException(RepositoryError.Corrupt, $"Blob {blob.Id} lies outside pack {packId}. Nothing was pruned; run verify to find the damage.");
                }

                var envelope = cached.AsSpan((int)blob.Offset, blob.Length);
                try
                {
                    BlobReader.Open(keys, compressor, blob.Id, blob, envelope);
                }
                catch (RepositoryException ex) when (ex.Error == RepositoryError.Corrupt)
                {
                    throw new RepositoryException(RepositoryError.Corrupt, $"{ex.Message} Nothing was pruned; run verify to find the damage.", ex);
                }

                builder.Add(blob.Id, envelope, blob.Compressed, blob.RawLength);
            }

            var stored = builder.Finish(keys.EncKey);
            var newId = RepositoryLayout.ContentId(stored);
            await backend.PutIfAbsentAsync(RepositoryLayout.PackName(newId), stored, cancellationToken).ConfigureAwait(false);
            written.Add(new IndexPack(newId, [.. builder.Blobs]));
            progress?.Report(new PruneProgress(PrunePhase.Repack, written.Count, layout.Count));
        }

        return written;
    }

    private static bool IsContentId(string id) =>
        id.Length == 64 && id.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    private sealed class PrunePlan
    {
        public List<string> Kept { get; } = [];

        public List<string> Deleted { get; } = [];

        public List<string> Repacked { get; } = [];

        public List<List<(string PackId, IndexBlob Blob)>> NewPacks { get; } = [];

        public long BlobsUnused { get; set; }

        public long BytesRemoved { get; set; }
    }
}
