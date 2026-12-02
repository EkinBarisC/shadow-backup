using System.Runtime.CompilerServices;

using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>What a storage operation was: its kind and the object name (or prefix, for a list).</summary>
internal sealed record StorageOperation(StorageOperationKind Kind, string Name)
{
    public bool IsWrite => Kind is StorageOperationKind.Put or StorageOperationKind.Delete;

    /// <summary>The kind and the top-level folder (<c>data</c>, <c>index</c>, <c>locks</c>...), stable across runs.</summary>
    public string Category => $"{Kind} {(Name.IndexOf('/', StringComparison.Ordinal) is var slash and >= 0 ? Name[..slash] : Name)}";

    public override string ToString() => $"{Kind} '{Name}'";
}

internal enum StorageOperationKind
{
    Put,
    Get,
    GetRange,
    List,
    Delete,
}

public enum FaultKind
{
    /// <summary>The operation throws <see cref="IOException"/> without any effect; later operations work again.</summary>
    Fail,

    /// <summary>
    /// A transient error after the write reached the storage (an SMB reply lost on the wire): the operation takes effect,
    /// the caller sees an <see cref="IOException"/>, and later operations work again. Reads behave like <see cref="Fail"/>.
    /// </summary>
    FailAfterWrite,

    /// <summary>
    /// Power loss: the operation never completes and has no effect (an unacknowledged write vanishes), and every later
    /// operation fails as if the process were gone.
    /// </summary>
    PowerLoss,

    /// <summary>
    /// Power loss right after the write reached the storage but before it was acknowledged: the operation takes effect,
    /// the caller sees an error, and every later operation fails.
    /// </summary>
    PowerLossAfterWrite,
}

/// <summary>
/// Injects <paramref name="Kind"/> at the operation numbered <paramref name="At"/> (0-based) among those matching
/// <paramref name="Where"/> (all operations when <see langword="null"/>), counted from <see cref="FaultInjectingBackend.Arm"/>.
/// </summary>
internal sealed record Fault(int At, FaultKind Kind, Func<StorageOperation, bool>? Where = null)
{
    public override string ToString() => $"{Kind} at operation {At}";
}

/// <summary>
/// An <see cref="IStorageBackend"/> wrapper that records every operation and can fail any chosen one or simulate a power
/// cut (<see cref="FaultKind"/>). Safe for concurrent calls: operations are numbered in the order they start.
/// </summary>
internal sealed class FaultInjectingBackend(IStorageBackend inner) : IStorageBackend
{
    private readonly Lock _lock = new();
    private readonly List<StorageOperation> _trace = [];
    private Fault? _fault;
    private int _matched;
    private bool _poweredOff;

    public IStorageBackend Inner => inner;

    /// <summary>Operations started since the last <see cref="Arm"/>, in start order.</summary>
    public IReadOnlyList<StorageOperation> Trace
    {
        get
        {
            lock (_lock)
            {
                return [.. _trace];
            }
        }
    }

    /// <summary>Whether the injected fault has fired.</summary>
    public bool Fired { get; private set; }

    /// <summary>Clears the trace, powers the "machine" back on, and arms <paramref name="fault"/> (none if null).</summary>
    public void Arm(Fault? fault)
    {
        lock (_lock)
        {
            _trace.Clear();
            _fault = fault;
            _matched = 0;
            _poweredOff = false;
            Fired = false;
        }
    }

    public async Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        var fault = Begin(StorageOperationKind.Put, name);
        if (fault is FaultKind.PowerLossAfterWrite or FaultKind.FailAfterWrite)
        {
            await inner.PutIfAbsentAsync(name, content, cancellationToken);
        }

        ThrowIf(fault);
        return await inner.PutIfAbsentAsync(name, content, cancellationToken);
    }

    public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        ThrowIf(Begin(StorageOperationKind.Get, name));
        return inner.GetAsync(name, cancellationToken);
    }

    public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default)
    {
        ThrowIf(Begin(StorageOperationKind.GetRange, name));
        return inner.GetRangeAsync(name, offset, length, cancellationToken);
    }

    public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIf(Begin(StorageOperationKind.List, prefix));
        await foreach (var name in inner.ListAsync(prefix, cancellationToken))
        {
            yield return name;
        }
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        var fault = Begin(StorageOperationKind.Delete, name);
        if (fault is FaultKind.PowerLossAfterWrite or FaultKind.FailAfterWrite)
        {
            await inner.DeleteAsync(name, cancellationToken);
        }

        ThrowIf(fault);
        await inner.DeleteAsync(name, cancellationToken);
    }

    /// <summary>Records the operation and returns the fault it suffers, if any.</summary>
    private FaultKind? Begin(StorageOperationKind kind, string name)
    {
        var operation = new StorageOperation(kind, name);
        lock (_lock)
        {
            if (_poweredOff)
            {
                return FaultKind.PowerLoss;
            }

            _trace.Add(operation);
            if (_fault is not { } fault || Fired || !(fault.Where?.Invoke(operation) ?? true) || _matched++ != fault.At)
            {
                return null;
            }

            Fired = true;
            var effective = (fault.Kind, operation.IsWrite) switch
            {
                (FaultKind.PowerLossAfterWrite, false) => FaultKind.PowerLoss,
                (FaultKind.FailAfterWrite, false) => FaultKind.Fail,
                _ => fault.Kind,
            };
            _poweredOff = effective is FaultKind.PowerLoss or FaultKind.PowerLossAfterWrite;
            return effective;
        }
    }

    private static void ThrowIf(FaultKind? fault)
    {
        if (fault is { } kind)
        {
            throw new IOException(kind is FaultKind.Fail or FaultKind.FailAfterWrite ? "Injected storage failure." : "Simulated power loss.");
        }
    }
}
