using System.Diagnostics;

namespace ShadowBackup.Service;

/// <summary>
/// A log destination that must never fail what was being logged: a write it refuses is dropped. The Windows Event Log
/// refuses a process it does not let write to the service's source ("Cannot open log for source ... You may not have
/// write access"), and the logging framework would throw that into the run or request that logged, failing it. The
/// rolling log file still has every entry.
/// </summary>
internal sealed class BestEffortLoggerProvider(ILoggerProvider inner) : ILoggerProvider
{
    private int _reported;

    public ILogger CreateLogger(string categoryName) => new BestEffortLogger(this, inner.CreateLogger(categoryName));

    public void Dispose() => inner.Dispose();

    /// <summary>Says once, where a debugger or trace listener sees it, why entries are dropped.</summary>
    private void Dropped(Exception exception)
    {
        if (Interlocked.Exchange(ref _reported, 1) == 0)
        {
            Trace.TraceWarning($"Log entries for {inner.GetType().Name} are dropped: {exception.Message}");
        }
    }

    private sealed class BestEffortLogger(BestEffortLoggerProvider provider, ILogger logger) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => logger.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => logger.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            try
            {
                logger.Log(logLevel, eventId, state, exception, formatter);
            }
            // What the Event Log throws when it refuses a write (an unopenable source, no access, a full or broken log):
            // logging must not fail the caller, and the other destinations have the entry.
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                or System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                provider.Dropped(ex);
            }
        }
    }
}
