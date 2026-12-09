using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;

namespace ShadowBackup.Service;

/// <summary>
/// The pipe server, waiting at most <paramref name="drainLimit"/> for its connections to close when the service stops,
/// then aborting them. The server stops first and Kestrel would otherwise wait the host's whole shutdown timeout for a
/// connection that never closes (its HTTP/2 loop over a named pipe can die when a client goes away mid-write), leaving the
/// scheduler, the runs and the index cache an already cancelled token. Every stream that waits on the service (the event
/// feed, presence) ends as the service stops, so a healthy connection closes well within the limit.
/// </summary>
internal sealed class DrainLimitedServer(IServer inner, TimeSpan drainLimit) : IServer
{
    /// <summary>How long the service's pipe server waits for its connections to close.</summary>
    public static readonly TimeSpan DefaultDrainLimit = TimeSpan.FromSeconds(10);

    public IFeatureCollection Features => inner.Features;

    public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
        where TContext : notnull => inner.StartAsync(application, cancellationToken);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drain.CancelAfter(drainLimit);
        await inner.StopAsync(drain.Token).ConfigureAwait(false);
    }

    public void Dispose() => inner.Dispose();

    /// <summary>Wraps the <see cref="IServer"/> registered in <paramref name="services"/> (Kestrel) in a <see cref="DrainLimitedServer"/>.</summary>
    public static void Decorate(IServiceCollection services, TimeSpan drainLimit)
    {
        var registered = services.Last(service => service.ServiceType == typeof(IServer));
        services.Remove(registered);
        services.AddSingleton<IServer>(provider => new DrainLimitedServer(Create(provider, registered), drainLimit));
    }

    private static IServer Create(IServiceProvider provider, ServiceDescriptor registered) =>
        registered.ImplementationInstance as IServer
        ?? registered.ImplementationFactory?.Invoke(provider) as IServer
        ?? (IServer)ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!);
}
