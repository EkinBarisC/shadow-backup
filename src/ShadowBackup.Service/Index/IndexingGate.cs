namespace ShadowBackup.Service.Index;

/// <summary>
/// What the <see cref="SnapshotIndexer"/> waits for before it indexes each snapshot: nothing in the service. Tests replace
/// it to hold indexing back, so they can observe a snapshot that is not indexed yet.
/// </summary>
internal class IndexingGate
{
    public virtual Task WaitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
