using System.Collections.Concurrent;
using System.Diagnostics;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>
/// A stand-in for the app's UI thread: one dedicated thread pumping a <see cref="SynchronizationContext"/>, as the WinUI
/// dispatcher does. ViewModels are built and read on it, so whatever they and <c>ServiceSession</c> post back lands here.
/// It records the longest single work item, so a test can tell that nothing blocked it.
/// </summary>
internal sealed class UiThread : IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
    private readonly Thread _thread;
    private long _longestWorkItemTicks;

    public UiThread()
    {
        // English formatting, to match the English resources the tests read, whatever the machine's culture.
        _thread = new Thread(Pump)
        {
            IsBackground = true,
            Name = "Test UI thread",
            CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US"),
            CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en-US"),
        };
        _thread.Start();
    }

    /// <summary>The longest any one work item kept the thread busy.</summary>
    public TimeSpan LongestWorkItem => TimeSpan.FromTicks(Interlocked.Read(ref _longestWorkItemTicks));

    /// <summary>Forgets the longest work item so far, so <see cref="LongestWorkItem"/> covers only what comes next.</summary>
    public void ResetLongestWorkItem() => Interlocked.Exchange(ref _longestWorkItemTicks, 0);

    /// <summary>Whether the calling code runs on this thread.</summary>
    public bool IsCurrent => Thread.CurrentThread == _thread;

    /// <summary>Runs <paramref name="action"/> on the thread.</summary>
    public Task InvokeAsync(Action action) => Run(() =>
    {
        action();
        return true;
    });

    /// <summary>Runs <paramref name="function"/> on the thread and returns its result.</summary>
    public Task<T> InvokeAsync<T>(Func<T> function) => Run(function);

    /// <summary>Runs <paramref name="function"/> on the thread; its continuations come back to the thread too.</summary>
    public Task<T> InvokeAsync<T>(Func<Task<T>> function) => Run(function).Unwrap();

    /// <summary>Runs <paramref name="function"/> on the thread; its continuations come back to the thread too.</summary>
    public Task InvokeAsync(Func<Task> function) => Run(function).Unwrap();

    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(5));
        _queue.Dispose();
    }

    private Task<T> Run<T>(Func<T> function)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(_ =>
        {
            try
            {
                completion.SetResult(function());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        }, null);
        return completion.Task;
    }

    private void Post(SendOrPostCallback callback, object? state)
    {
        try
        {
            _queue.Add((callback, state));
        }
        catch (InvalidOperationException)
        {
            // Disposed: the "window" is closed, and late posts are dropped as the dispatcher would.
        }
    }

    private void Pump()
    {
        SynchronizationContext.SetSynchronizationContext(new Context(this));
        foreach (var (callback, state) in _queue.GetConsumingEnumerable())
        {
            var started = Stopwatch.GetTimestamp();
            callback(state);
            var elapsed = Stopwatch.GetElapsedTime(started).Ticks;
            if (elapsed > Interlocked.Read(ref _longestWorkItemTicks))
            {
                Interlocked.Exchange(ref _longestWorkItemTicks, elapsed);
            }
        }
    }

    private sealed class Context(UiThread thread) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => thread.Post(d, state);

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException("Nothing may block the UI thread.");

        public override SynchronizationContext CreateCopy() => this;
    }
}
