using Microsoft.Extensions.Logging;

namespace ShadowBackup.App.Shell;

/// <summary>
/// Writes exceptions nothing handled to the app's log, with their stack, so a crash can be understood afterwards. It
/// only logs: the exception is left as it was (not handled, not marked observed), and the app ends as it would have.
/// The app reports the UI thread's (<c>Application.UnhandledException</c>) through <see cref="Unhandled"/>;
/// <see cref="Watch"/> follows other threads' and faulted tasks nobody awaited.
/// </summary>
public static partial class CrashLog
{
    /// <summary>
    /// Logs every exception that ends a thread (<see cref="AppDomain.UnhandledException"/>) and every faulted task
    /// nobody awaited (<see cref="TaskScheduler.UnobservedTaskException"/>) to <paramref name="logger"/>, until disposed.
    /// </summary>
    public static IDisposable Watch(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        void OnThread(object? sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception exception)
            {
                Unhandled(logger, exception, nameof(AppDomain));
            }
        }

        void OnTask(object? sender, UnobservedTaskExceptionEventArgs e) => LogUnobserved(logger, e.Exception);

        AppDomain.CurrentDomain.UnhandledException += OnThread;
        TaskScheduler.UnobservedTaskException += OnTask;
        return new Unsubscriber(() =>
        {
            AppDomain.CurrentDomain.UnhandledException -= OnThread;
            TaskScheduler.UnobservedTaskException -= OnTask;
        });
    }

    /// <summary>Logs <paramref name="exception"/>, which nothing handled in <paramref name="source"/>.</summary>
    public static void Unhandled(ILogger logger, Exception exception, string source)
    {
        ArgumentNullException.ThrowIfNull(logger);
        LogUnhandled(logger, source, exception);
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "Unhandled exception in {Source}")]
    private static partial void LogUnhandled(ILogger logger, string source, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "A faulted task nobody awaited")]
    private static partial void LogUnobserved(ILogger logger, Exception exception);

    private sealed class Unsubscriber(Action unsubscribe) : IDisposable
    {
        public void Dispose() => unsubscribe();
    }
}
