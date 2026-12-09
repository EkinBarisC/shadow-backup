using Grpc.Core;
using Grpc.Net.Client;

using ShadowBackup.Contracts;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// A client's <c>Events.Watch</c> stream, read the way a test needs it: the next event, the events up to one that
/// matches, everything received so far.
/// </summary>
internal sealed class EventFeed : IDisposable
{
    private static readonly TimeSpan Patience = TestPatience.ServiceAction;

    private readonly AsyncServerStreamingCall<ServiceEvent> _call;
    private readonly List<ServiceEvent> _received = [];

    private EventFeed(AsyncServerStreamingCall<ServiceEvent> call) => _call = call;

    /// <summary>Every event read so far, in order.</summary>
    public IReadOnlyList<ServiceEvent> Received => _received;

    /// <summary>Starts watching on <paramref name="channel"/>.</summary>
    public static EventFeed Watch(GrpcChannel channel) =>
        new(new Contracts.Events.EventsClient(channel).Watch(new WatchEventsRequest(), cancellationToken: TestContext.Current.CancellationToken));

    /// <summary>The next event.</summary>
    public async Task<ServiceEvent> NextAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Patience);
        if (!await _call.ResponseStream.MoveNext(timeout.Token))
        {
            throw new InvalidOperationException("The feed ended.");
        }

        _received.Add(_call.ResponseStream.Current);
        return _call.ResponseStream.Current;
    }

    /// <summary>Reads until an event matches <paramref name="match"/> and returns it.</summary>
    public async Task<ServiceEvent> UntilAsync(Func<ServiceEvent, bool> match)
    {
        while (true)
        {
            var next = await NextAsync();
            if (match(next))
            {
                return next;
            }
        }
    }

    public void Dispose() => _call.Dispose();
}
