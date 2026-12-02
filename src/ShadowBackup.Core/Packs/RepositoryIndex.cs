using ShadowBackup.Compression;
using ShadowBackup.Crypto;
using ShadowBackup.Format;
using ShadowBackup.Storage;

namespace ShadowBackup.Packs;

/// <summary>Where a blob is stored: its pack and its index entry.</summary>
internal sealed record BlobLocation(string PackId, IndexBlob Blob);

/// <summary>
/// The in-memory merged view of all index files (docs/format.md §9): the union of every index file
/// minus those listed in some file's <c>supersedes</c>.
/// </summary>
internal sealed class RepositoryIndex
{
    private readonly Dictionary<BlobId, BlobLocation> _blobs = [];
    private readonly Dictionary<string, List<IndexBlob>> _packs = new(StringComparer.Ordinal);

    public int Count => _blobs.Count;

    /// <summary>Every indexed pack with all of its index entries, including blobs also stored in another pack.</summary>
    public IReadOnlyDictionary<string, List<IndexBlob>> Packs => _packs;

    public static async Task<RepositoryIndex> LoadAsync(IStorageBackend backend, RepositoryKeys keys, ICompressor compressor, CancellationToken cancellationToken)
    {
        var documents = new Dictionary<string, IndexDocument>(StringComparer.Ordinal);
        await foreach (var name in backend.ListAsync(RepositoryLayout.IndexPrefix, cancellationToken).ConfigureAwait(false))
        {
            var stored = await backend.GetAsync(name, cancellationToken).ConfigureAwait(false);
            var id = name[RepositoryLayout.IndexPrefix.Length..];
            documents[id] = SealedDocument.Open(name, keys.EncKey, ObjectType.Index, stored, FormatJson.Default.IndexDocument, compressor);
        }

        return FromDocuments(documents);
    }

    /// <summary>Merges index documents (keyed by index file ID), leaving out those some other document supersedes.</summary>
    public static RepositoryIndex FromDocuments(IReadOnlyDictionary<string, IndexDocument> documents)
    {
        var superseded = documents.Values.SelectMany(document => document.Supersedes).ToHashSet(StringComparer.Ordinal);
        var index = new RepositoryIndex();
        foreach (var (id, document) in documents.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (superseded.Contains(id))
            {
                continue;
            }

            foreach (var pack in document.Packs)
            {
                index.Add(pack.Id, pack.Blobs);
            }
        }

        return index;
    }

    public bool Contains(BlobId id) => _blobs.ContainsKey(id);

    public bool TryGet(BlobId id, out BlobLocation location) => _blobs.TryGetValue(id, out location!);

    public void Add(string packId, IEnumerable<IndexBlob> blobs)
    {
        if (!_packs.TryGetValue(packId, out var entries))
        {
            entries = [];
            _packs[packId] = entries;
        }

        foreach (var blob in blobs)
        {
            entries.Add(blob);
            _blobs.TryAdd(blob.Id, new BlobLocation(packId, blob));
        }
    }
}
