using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// Stopping the service: the pipe server waits a bounded time for its connections to close, so a connection that never
/// does (Kestrel's HTTP/2 loop over a named pipe can die when a client goes away mid-write) cannot use up the host's
/// whole shutdown timeout, leaving the scheduler, the runs and the index cache no time to stop.
/// </summary>
public sealed class ServiceStopTests
{
    [Fact]
    public async Task A_connection_that_never_closes_holds_the_stop_only_for_the_drain_limit()
    {
        var stuck = new NeverDrainingServer();
        var server = new DrainLimitedServer(stuck, TimeSpan.FromMilliseconds(200));
        var started = TimeProvider.System.GetTimestamp();

        await server.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.True(stuck.Aborted, "the server was told to abort its connections");
        Assert.InRange(TimeProvider.System.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_stop_the_host_cuts_short_is_cut_short_sooner_than_the_drain_limit()
    {
        var stuck = new NeverDrainingServer();
        var server = new DrainLimitedServer(stuck, TimeSpan.FromMinutes(10));
        using var host = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await server.StopAsync(host.Token).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.True(stuck.Aborted);
    }

    /// <summary>As Kestrel: StopAsync waits for its connections to close, and aborts them when its token is cancelled.</summary>
    private sealed class NeverDrainingServer : IServer
    {
        public bool Aborted { get; private set; }

        public IFeatureCollection Features { get; } = new FeatureCollection();

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
            where TContext : notnull => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Aborted = true;
            }
        }

        public void Dispose()
        {
        }
    }
}
