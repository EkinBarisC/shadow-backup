using ShadowBackup.Compression;
using ShadowBackup.Crypto;
using ShadowBackup.Format;
using ShadowBackup.Storage;

namespace ShadowBackup.Packs;

/// <summary>
/// Stores blobs for one run: deduplicates against the index, compresses, encrypts, fills packs per blob type,
/// uploads each pack when full, and finally writes one index file for the packs it uploaded
/// (docs/format.md §13.1 steps 3–5). Not thread-safe.
/// </summary>
internal sealed class BlobWriter(IStorageBackend backend, RepositoryKeys keys, ICompressor compressor, RepositoryIndex index, int packTargetSize)
{
    private readonly Dictionary<BlobType, PackBuilder> _open = [];
    private readonly HashSet<BlobId> _pending = [];
    private readonly List<IndexPack> _uploaded = [];

    /// <summary>Stored bytes this run added to the repository: packs and index files.</summary>
    public long BytesAdded { get; private set; }

    /// <summary>Stores <paramref name="plaintext"/> unless a blob with the same ID exists, and returns its ID.</summary>
    public async Task<BlobId> AddAsync(BlobType type, ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken)
    {
        var id = BlobId.Compute(keys.MacKey, plaintext.Span);
        if (index.Contains(id) || !_pending.Add(id))
        {
            return id;
        }

        var compressed = compressor.TryCompress(plaintext.Span);
        var envelope = Envelope.Seal(keys.EncKey, ObjectTypeOf(type), compressed ?? plaintext.Span);

        if (!_open.TryGetValue(type, out var pack))
        {
            pack = new PackBuilder(type);
            _open[type] = pack;
        }

        pack.Add(id, envelope, compressed is not null, plaintext.Length);
        if (pack.Length >= packTargetSize)
        {
            await UploadAsync(pack, cancellationToken).ConfigureAwait(false);
            _open.Remove(type);
        }

        return id;
    }

    /// <summary>Uploads the partly filled packs, then the index file describing every pack of this run.</summary>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        foreach (var pack in _open.Values.ToList())
        {
            await UploadAsync(pack, cancellationToken).ConfigureAwait(false);
        }

        _open.Clear();
        if (_uploaded.Count == 0)
        {
            return;
        }

        // Every pack above is durable at this point, so the index never points at missing data.
        var document = new IndexDocument(Supersedes: [], Packs: [.. _uploaded]);
        var stored = SealedDocument.Seal(keys.EncKey, ObjectType.Index, document, FormatJson.Default.IndexDocument, compressor);
        await backend.PutIfAbsentAsync(RepositoryLayout.IndexName(RepositoryLayout.ContentId(stored)), stored, cancellationToken).ConfigureAwait(false);
        BytesAdded += stored.Length;
        _uploaded.Clear();
    }

    internal static ObjectType ObjectTypeOf(BlobType type) => type switch
    {
        BlobType.Data => ObjectType.DataBlob,
        BlobType.Tree => ObjectType.TreeBlob,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    private async Task UploadAsync(PackBuilder pack, CancellationToken cancellationToken)
    {
        var stored = pack.Finish(keys.EncKey);
        var packId = RepositoryLayout.ContentId(stored);
        await backend.PutIfAbsentAsync(RepositoryLayout.PackName(packId), stored, cancellationToken).ConfigureAwait(false);
        BytesAdded += stored.Length;
        _uploaded.Add(new IndexPack(packId, [.. pack.Blobs]));
        index.Add(packId, pack.Blobs);
        _pending.ExceptWith(pack.Blobs.Select(blob => blob.Id));
    }
}
