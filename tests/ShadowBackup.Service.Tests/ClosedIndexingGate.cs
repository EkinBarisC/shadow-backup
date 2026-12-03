using ShadowBackup.Service.Index;

namespace ShadowBackup.Service.Tests;

/// <summary>Holds the service's indexing back until <see cref="Open"/>, so a test can see a snapshot that is not indexed yet.</summary>
internal sealed class ClosedIndexingGate : IndexingGate
{
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Open() => _opened.TrySetResult();

    public override Task WaitAsync(CancellationToken cancellationToken) => _opened.Task.WaitAsync(cancellationToken);
}
