using System.Runtime.ExceptionServices;

namespace ShadowBackup.Pipelines;

/// <summary>
/// Shared fate of the stages of one pipeline: the first real error is kept and cancels every stage, so the run
/// fails with that error instead of the cancellations it caused. Cancelling the outer token cancels the stages too.
/// </summary>
internal sealed class PipelineScope : IDisposable
{
    private readonly CancellationToken _outer;
    private readonly CancellationTokenSource _cts;
    private Exception? _error;

    public PipelineScope(CancellationToken outer)
    {
        _outer = outer;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
    }

    /// <summary>Cancelled when the outer token is cancelled or any stage fails.</summary>
    public CancellationToken Token => _cts.Token;

    /// <summary>
    /// Records <paramref name="error"/> unless it is a cancellation caused by this scope, then cancels every stage.
    /// </summary>
    public void Fail(Exception error)
    {
        if (!(error is OperationCanceledException && _cts.IsCancellationRequested))
        {
            Interlocked.CompareExchange(ref _error, error, null);
        }

        Cancel();
    }

    /// <summary>Stops every stage without recording an error.</summary>
    public void Cancel()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The pipeline is already over.
        }
    }

    /// <summary>Runs one stage worker on the thread pool; its exception fails the scope instead of the returned task.</summary>
    public Task Run(Func<CancellationToken, Task> work) => Task.Run(async () =>
    {
        try
        {
            await work(Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    });

    /// <summary>Throws the first recorded error, else <see cref="OperationCanceledException"/> if the scope was cancelled.</summary>
    public void ThrowIfFailed()
    {
        if (Volatile.Read(ref _error) is { } error)
        {
            ExceptionDispatchInfo.Throw(error);
        }

        _outer.ThrowIfCancellationRequested();
        if (_cts.IsCancellationRequested)
        {
            throw new OperationCanceledException(_cts.Token);
        }
    }

    public void Dispose() => _cts.Dispose();
}
