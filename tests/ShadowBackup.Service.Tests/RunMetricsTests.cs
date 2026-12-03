using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

using Microsoft.Extensions.DependencyInjection;

using ShadowBackup.Service.Runs;

namespace ShadowBackup.Service.Tests;

/// <summary>The service's <c>System.Diagnostics.Metrics</c> instruments (what <c>dotnet-counters</c> shows) for runs, throughput and queue state.</summary>
public sealed class RunMetricsTests
{
    [Fact]
    public async Task A_backup_run_is_counted_with_its_throughput_and_leaves_nothing_queued_or_active()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, "a.bin"), TestData.Random(10_000, 1));
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", "pw");
        var meters = service.Services.GetRequiredService<IMeterFactory>();
        var totals = new ConcurrentDictionary<string, long>();
        using var listener = new MeterListener
        {
            // Only this service instance's meter: tests run several services in one process.
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == RunMetrics.MeterName && instrument.Meter.Scope == meters)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            totals.AddOrUpdate(instrument.Name, value, (_, total) => total + value);
            foreach (var tag in tags)
            {
                if (tag.Key == "status")
                {
                    totals.AddOrUpdate($"{instrument.Name}.{tag.Value}", value, (_, total) => total + value);
                }
            }
        });
        listener.Start();

        var result = await service.Cli().RunAsync("backup", source, "--repo", "laptop");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Equal(1, totals.GetValueOrDefault("shadowbackup.runs.started"));
        Assert.Equal(1, totals.GetValueOrDefault("shadowbackup.runs.ended.Succeeded"));
        Assert.Equal(0, totals.GetValueOrDefault("shadowbackup.runs.active"));
        Assert.Equal(0, totals.GetValueOrDefault("shadowbackup.runs.queued"));
        Assert.Equal(10_000, totals.GetValueOrDefault("shadowbackup.backup.bytes_read"));
        Assert.Equal(1, totals.GetValueOrDefault("shadowbackup.backup.files"));
        Assert.True(totals.GetValueOrDefault("shadowbackup.backup.bytes_added") > 0);
    }
}
