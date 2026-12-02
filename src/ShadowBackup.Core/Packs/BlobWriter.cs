using System.Buffers;
using System.Threading.Channels;

using ShadowBackup.Compression;
using ShadowBackup.Crypto;
using ShadowBackup.Format;
using ShadowBackup.Pipelines;
using ShadowBackup.Runs;
using ShadowBackup.Storage;

namespace ShadowBackup.Packs;

/// <summary>
/// Stores the blobs of one run through parallel stages over bounded channels (docs/format.md §13.1 steps 3–5):
/// hash (Blob ID, deduplicated against the index and the run), compress+encrypt, pack (per blob type), write
/// (packs uploaded concurrently). An index file is written after every <see cref="BackupPipelineOptions.IndexEveryPacks"/>
/// uploaded packs and at the end, so an interrupted run's packs are reused by the next run (resume).
/// <see cref="AddAsync"/> may be called from several threads; it waits while the chunk data in flight is at the
/// <see cref="BackupPipelineOptions.BufferBudget"/>. Any stage failure fails the whole <see cref="PipelineScope"/>.
/// </summary>
internal sealed class BlobWriter : IAsyncDisposable
{
    private readonly IStorageBackend _backend;
    private readonly RepositoryKeys _keys;
    private readonly Func<ICompressor> _createCompressor;
    private readonly RepositoryIndex _index;
    private readonly int _packTargetSize;
    private readonly PipelineScope _scope;
    private readonly MemoryBudget _budget;
    private readonly Channel<PendingBlob> _toHash;
    private readonly Channel<ClaimedBlob> _toSeal;
    private readonly Channel<SealedBlob> _toPack;
    private readonly Channel<FinishedPack> _toWrite;
    private readonly Lock _lock = new();
    private readonly HashSet<BlobId> _claimed = [];
    private readonly List<IndexPack> _written = [];
    private readonly List<IndexPack> _indexed = [];
    private readonly int _indexEveryPacks;
    private readonly Task[] _hashers;
    private readonly Task[] _sealers;
    private readonly Task _packer;
    private readonly Task[] _uploaders;
    private long _bytesAdded;

    private BlobWriter(
        IStorageBackend backend,
        RepositoryKeys keys,
        Func<ICompressor> createCompressor,
        RepositoryIndex index,
        int packTargetSize,
        PipelineScope scope,
        BackupPipelineOptions options)
    {
        _backend = backend;
        _keys = keys;
        _createCompressor = createCompressor;
        _index = index;
        _packTargetSize = packTargetSize;
        _scope = scope;
        _indexEveryPacks = options.IndexEveryPacks;
        _budget = new MemoryBudget(options.BufferBudget);
        _toHash = Bounded<PendingBlob>(options.Hashers * 2);
        _toSeal = Bounded<ClaimedBlob>(options.Sealers * 2);
        _toPack = Bounded<SealedBlob>(options.Sealers * 2);
        _toWrite = Bounded<FinishedPack>(1);

        // A failure anywhere closes the entry stage, so its workers drain the items still queued and cancel their IDs.
        scope.Token.Register(() => _toHash.Writer.TryComplete());
        _hashers = [.. Enumerable.Range(0, options.Hashers).Select(_ => scope.Run(HashAsync))];
        _sealers = [.. Enumerable.Range(0, options.Sealers).Select(_ => scope.Run(SealAsync))];
        _packer = scope.Run(PackAsync);
        _uploaders = [.. Enumerable.Range(0, options.Uploaders).Select(_ => scope.Run(WriteAsync))];
    }

    /// <summary>Stored bytes this run added to the repository: packs and index files. Final after <see cref="CompleteAsync"/>.</summary>
    public long BytesAdded => Interlocked.Read(ref _bytesAdded);

    public static BlobWriter Start(
        IStorageBackend backend,
        RepositoryKeys keys,
        Func<ICompressor> createCompressor,
        RepositoryIndex index,
        int packTargetSize,
        PipelineScope scope,
        BackupPipelineOptions options) =>
        new(backend, keys, createCompressor, index, packTargetSize, scope, options);

    /// <summary>
    /// Queues <paramref name="plaintext"/> (copied, so the caller may reuse its buffer) and returns once it is queued.
    /// The returned task completes with the blob's ID as soon as it is hashed; the blob is stored unless a blob with the
    /// same ID exists or is already queued. It is cancelled if the pipeline fails first.
    /// </summary>
    public async ValueTask<Task<BlobId>> AddAsync(BlobType type, ReadOnlyMemory<byte> plaintext)
    {
        var token = _scope.Token;
        long reserved;
        try
        {
            reserved = await _budget.AcquireAsync(plaintext.Length, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _scope.ThrowIfFailed();
            throw;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(plaintext.Length);
        plaintext.Span.CopyTo(buffer);
        var blob = new PendingBlob(type, buffer, plaintext.Length, reserved, new TaskCompletionSource<BlobId>(TaskCreationOptions.RunContinuationsAsynchronously));
        try
        {
            await _toHash.Writer.WriteAsync(blob, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException)
        {
            Drop(blob);
            _scope.ThrowIfFailed();
            throw;
        }

        return blob.Id.Task;
    }

    /// <summary>
    /// Stores everything queued: waits for every stage, uploads the partly filled packs, then writes the index file
    /// describing every pack of this run. Throws the first stage failure.
    /// </summary>
    public async Task CompleteAsync()
    {
        _toHash.Writer.TryComplete();
        await Task.WhenAll(_hashers).ConfigureAwait(false);
        _toSeal.Writer.TryComplete();
        await Task.WhenAll(_sealers).ConfigureAwait(false);
        _toPack.Writer.TryComplete();
        await _packer.ConfigureAwait(false);
        _toWrite.Writer.TryComplete();
        await Task.WhenAll(_uploaders).ConfigureAwait(false);
        _scope.ThrowIfFailed();

        if (_written.Count > 0)
        {
            await WriteIndexAsync([.. _written], _scope.Token).ConfigureAwait(false);
            _indexed.AddRange(_written);
            _written.Clear();
        }

        foreach (var pack in _indexed)
        {
            _index.Add(pack.Id, pack.Blobs);
        }

        _indexed.Clear();
    }

    /// <summary>Stops the stages (if <see cref="CompleteAsync"/> did not finish them) and waits until none is running.</summary>
    public async ValueTask DisposeAsync()
    {
        _scope.Cancel();
        await Task.WhenAll([.. _hashers, .. _sealers, _packer, .. _uploaders]).ConfigureAwait(false);
    }

    internal static ObjectType ObjectTypeOf(BlobType type) => type switch
    {
        BlobType.Data => ObjectType.DataBlob,
        BlobType.Tree => ObjectType.TreeBlob,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    private static Channel<T> Bounded<T>(int capacity) =>
        Channel.CreateBounded<T>(new BoundedChannelOptions(Math.Max(1, capacity)) { FullMode = BoundedChannelFullMode.Wait });

    /// <summary>Hash stage: assigns the Blob ID and lets only the first copy of each new blob through.</summary>
    private async Task HashAsync(CancellationToken token)
    {
        // Drains until the channel is closed, even after a failure, so no caller waits forever for an ID.
        await foreach (var blob in _toHash.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var id = BlobId.Compute(_keys.MacKey, blob.Buffer.AsSpan(0, blob.Length));
                blob.Id.TrySetResult(id);
                bool claimed;
                lock (_lock)
                {
                    // The index is only read while the run is in progress (CompleteAsync adds to it at the end).
                    claimed = !_index.Contains(id) && _claimed.Add(id);
                }

                if (claimed)
                {
                    await _toSeal.Writer.WriteAsync(new ClaimedBlob(blob, id), token).ConfigureAwait(false);
                }
                else
                {
                    Drop(blob);
                }
            }
            catch (Exception ex)
            {
                blob.Id.TrySetCanceled(CancellationToken.None);
                Drop(blob);
                _scope.Fail(ex);
            }
        }
    }

    /// <summary>Compress+encrypt stage.</summary>
    private async Task SealAsync(CancellationToken token)
    {
        using var compressor = _createCompressor();
        await foreach (var (blob, id) in _toSeal.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            var plaintext = blob.Buffer.AsSpan(0, blob.Length);
            var compressed = compressor.TryCompress(plaintext);
            var envelope = Envelope.Seal(_keys.EncKey, ObjectTypeOf(blob.Type), compressed ?? plaintext);
            ArrayPool<byte>.Shared.Return(blob.Buffer);
            await _toPack.Writer.WriteAsync(new SealedBlob(blob.Type, id, envelope, compressed is not null, blob.Length, blob.Reserved), token).ConfigureAwait(false);
        }
    }

    /// <summary>Pack stage: one open pack per blob type, handed to the writers when it reaches the target size.</summary>
    private async Task PackAsync(CancellationToken token)
    {
        var open = new Dictionary<BlobType, PackBuilder>();
        await foreach (var blob in _toPack.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            if (!open.TryGetValue(blob.Type, out var pack))
            {
                pack = new PackBuilder(blob.Type);
                open[blob.Type] = pack;
            }

            pack.AddOwned(blob.Id, blob.Envelope, blob.Compressed, blob.RawLength);
            _budget.Release(blob.Reserved);
            if (pack.Length >= _packTargetSize)
            {
                open.Remove(blob.Type);
                await _toWrite.Writer.WriteAsync(new FinishedPack(pack.Finish(_keys.EncKey), [.. pack.Blobs]), token).ConfigureAwait(false);
            }
        }

        foreach (var pack in open.Values)
        {
            await _toWrite.Writer.WriteAsync(new FinishedPack(pack.Finish(_keys.EncKey), [.. pack.Blobs]), token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Write stage: uploads packs; several run at once. Every <see cref="BackupPipelineOptions.IndexEveryPacks"/> packs
    /// the uploader that completes the batch writes an index file for it, so the next run can resume from there.
    /// </summary>
    private async Task WriteAsync(CancellationToken token)
    {
        await foreach (var pack in _toWrite.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            var packId = RepositoryLayout.ContentId(pack.Content);
            await _backend.PutIfAbsentAsync(RepositoryLayout.PackName(packId), pack.Content, token).ConfigureAwait(false);
            Interlocked.Add(ref _bytesAdded, pack.Content.Length);
            IndexPack[]? batch = null;
            lock (_lock)
            {
                _written.Add(new IndexPack(packId, pack.Blobs));
                if (_written.Count >= _indexEveryPacks)
                {
                    batch = [.. _written];
                    _written.Clear();
                    _indexed.AddRange(batch);
                }
            }

            if (batch is not null)
            {
                await WriteIndexAsync(batch, token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Writes an index file for <paramref name="packs"/>, which must all be durable already.</summary>
    private async Task WriteIndexAsync(IndexPack[] packs, CancellationToken token)
    {
        using var compressor = _createCompressor();
        var document = new IndexDocument(Supersedes: [], Packs: packs);
        var stored = SealedDocument.Seal(_keys.EncKey, ObjectType.Index, document, FormatJson.Default.IndexDocument, compressor);
        await _backend.PutIfAbsentAsync(RepositoryLayout.IndexName(RepositoryLayout.ContentId(stored)), stored, token).ConfigureAwait(false);
        Interlocked.Add(ref _bytesAdded, stored.Length);
    }

    private void Drop(PendingBlob blob)
    {
        ArrayPool<byte>.Shared.Return(blob.Buffer);
        _budget.Release(blob.Reserved);
    }

    private sealed record PendingBlob(BlobType Type, byte[] Buffer, int Length, long Reserved, TaskCompletionSource<BlobId> Id);

    private sealed record ClaimedBlob(PendingBlob Blob, BlobId Id);

    private sealed record SealedBlob(BlobType Type, BlobId Id, byte[] Envelope, bool Compressed, int RawLength, long Reserved);

    private sealed record FinishedPack(byte[] Content, IReadOnlyList<IndexBlob> Blobs);
}
