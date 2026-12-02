using Microsoft.Extensions.Logging;

using ShadowBackup.Format;

namespace ShadowBackup.Locks;

/// <summary>
/// A held lock. It refreshes itself in the background every <see cref="LockEnvironment.RefreshInterval"/> by writing a
/// new lock and deleting the old one, and is released (deleted) on dispose.
/// </summary>
internal sealed partial class RepositoryLock : IAsyncDisposable
{
    private readonly LockManager _manager;
    private readonly ILogger _logger;
    private readonly LockDocument _document;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _refreshLoop;
    private volatile string _name;

    internal RepositoryLock(LockManager manager, string name, LockDocument document, ILogger logger)
    {
        _manager = manager;
        _logger = logger;
        _name = name;
        _document = document;
        _refreshLoop = RefreshLoopAsync(_stop.Token);
    }

    /// <summary>The lock's current object name; it changes on every refresh.</summary>
    public string Name => _name;

    public bool Exclusive => _document.Exclusive;

    /// <summary>Writes a lock with a new <c>refreshed</c> time, then deletes the previous one.</summary>
    public async Task RefreshAsync()
    {
        var refreshed = _document with { Refreshed = _manager.Environment.Time.GetUtcNow() };

        // Not cancellable: stopping between the write and the swap would leak the new lock.
        var newName = await _manager.WriteAsync(refreshed, CancellationToken.None).ConfigureAwait(false);
        var oldName = _name;
        _name = newName;
        await _manager.DeleteAsync(oldName, CancellationToken.None).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _refreshLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _stop.Dispose();
        await _manager.DeleteAsync(_name, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RefreshLoopAsync(CancellationToken stop)
    {
        var interval = _manager.Environment.RefreshInterval;
        while (true)
        {
            await Task.Delay(interval, _manager.Environment.Time, stop).ConfigureAwait(false);
            try
            {
                await RefreshAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or Storage.StorageConflictException or UnauthorizedAccessException)
            {
                // Retried at the next interval; the lock only turns stale after several misses.
                LogRefreshFailed(_logger, _name, interval, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not refresh lock {LockName}; retrying in {Interval}")]
    private static partial void LogRefreshFailed(ILogger logger, string lockName, TimeSpan interval, Exception exception);
}
