using System.Diagnostics;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ShadowBackup.Service.Tests;

public sealed class ServiceLoggingTests
{
    [Fact]
    public async Task The_service_writes_structured_logs_to_a_rolling_file_under_its_data_folder()
    {
        await using var service = await ServiceTestHost.StartAsync();

        var logFile = Assert.Single(Directory.GetFiles(Path.Combine(service.DataDirectory, "logs"), "service-*.log"));
        var events = ReadShared(logFile)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .ToList();
        Assert.Contains(events, e => e.TryGetProperty("PipeName", out var pipe) && pipe.GetString() == service.PipeName);
    }

    [Fact]
    public async Task A_test_host_keeps_its_service_logs_in_the_log_archive_when_it_stops()
    {
        using var archive = new TempDirectory();
        var service = await ServiceTestHost.StartAsync();
        service.LogArchiveDirectory = archive.Path;

        await service.DisposeAsync();

        var kept = Assert.Single(Directory.GetFiles(archive.Path, "service-*.log", SearchOption.AllDirectories));
        Assert.Contains(service.PipeName, File.ReadAllText(kept), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Critical_service_events_go_to_the_Windows_Event_Log()
    {
        Assert.SkipUnless(EventSourceExists(), $"The \"{ServiceApplication.EventLogSource}\" event source is not registered (scripts/dev-setup.ps1 registers it; creating it needs elevation).");
        await using var service = await ServiceTestHost.StartAsync();
        var marker = $"Event log test {Guid.NewGuid():N}";
        var since = DateTime.Now.AddSeconds(-1);

#pragma warning disable CA1848, CA2254 // A one-off test message.
        service.Services.GetRequiredService<ILoggerFactory>().CreateLogger("ShadowBackup.Service.Tests").LogCritical(marker);
#pragma warning restore CA1848, CA2254

        using var application = new EventLog("Application");
        Assert.Contains(
            application.Entries.Cast<EventLogEntry>().Where(entry => entry.TimeGenerated >= since),
            entry => entry.Source == ServiceApplication.EventLogSource && entry.Message.Contains(marker, StringComparison.Ordinal));
    }

    [Fact]
    public void An_event_log_that_cannot_be_written_does_not_fail_what_was_logged()
    {
        // As the Event Log answers a process it refuses ("Cannot open log for source ... You may not have write access").
        using var refusing = new BestEffortLoggerProvider(new RefusingLoggerProvider());
        using var factory = LoggerFactory.Create(logging => logging.AddProvider(refusing));
        var logger = factory.CreateLogger("ShadowBackup.Service.Tests");

#pragma warning disable CA1848 // A one-off test message.
        var logged = Record.Exception(() => logger.LogError("A verify found damage"));
#pragma warning restore CA1848

        Assert.Null(logged);
    }

    private sealed class RefusingLoggerProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Refusing();

        public void Dispose()
        {
        }

        private sealed class Refusing : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                throw new InvalidOperationException("Cannot open log for source 'Shadow Backup'. You may not have write access.");
        }
    }

    private static bool EventSourceExists()
    {
        try
        {
            return EventLog.SourceExists(ServiceApplication.EventLogSource);
        }
        catch (System.Security.SecurityException)
        {
            // Searching every log, including Security, needs elevation; unelevated it cannot be told.
            return false;
        }
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
