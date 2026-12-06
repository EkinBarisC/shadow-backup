using System.Runtime.CompilerServices;

using Microsoft.Extensions.Logging;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests;

/// <summary>
/// An exception nothing handled reaches the app's log with its stack, and is left as it was: the app still crashes as
/// it would have (the log is for finding out why afterwards).
/// </summary>
public sealed class CrashLogTests
{
    [Fact]
    public void An_unhandled_exception_on_the_UI_thread_is_logged_with_where_it_came_from()
    {
        var logger = new RecordingLogger();
        var exception = new InvalidOperationException("boom");

        CrashLog.Unhandled(logger, exception, "XAML");

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Critical, entry.Level);
        Assert.Same(exception, entry.Exception);
        Assert.Contains("XAML", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_faulted_task_nobody_awaited_is_logged_and_stays_unobserved()
    {
        var logger = new RecordingLogger();
        var observed = new List<bool>();
        void Record(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.InnerExceptions.Any(inner => inner.Message == Marker))
            {
                lock (observed)
                {
                    observed.Add(e.Observed);
                }
            }
        }

        using (CrashLog.Watch(logger))
        {
            // After the crash log's handler, so it sees whether that one marked the exception observed.
            TaskScheduler.UnobservedTaskException += Record;
            try
            {
                await FaultAndForgetAsync();
                for (var i = 0; i < 50 && !logger.Entries.Any(IsOurs); i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    await Task.Delay(20, TestContext.Current.CancellationToken);
                }
            }
            finally
            {
                TaskScheduler.UnobservedTaskException -= Record;
            }
        }

        var entry = Assert.Single(logger.Entries, IsOurs);
        Assert.Equal(LogLevel.Error, entry.Level);
        lock (observed)
        {
            Assert.Equal([false], observed);
        }
    }

    private const string Marker = "CrashLogTests: faulted and forgotten";

    private static bool IsOurs(RecordingLogger.Entry entry) =>
        entry.Exception is AggregateException aggregate && aggregate.InnerExceptions.Any(inner => inner.Message == Marker);

    /// <summary>Faults a task and drops it, in a frame of its own so nothing keeps it alive.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task FaultAndForgetAsync()
    {
        var task = Task.Run(new Action(() => throw new InvalidOperationException(Marker)));
        await task.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<Entry> _entries = [];

        public IReadOnlyList<Entry> Entries
        {
            get
            {
                lock (_entries)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
            {
                _entries.Add(new Entry(logLevel, exception, formatter(state, exception)));
            }
        }

        public sealed record Entry(LogLevel Level, Exception? Exception, string Message);
    }
}
