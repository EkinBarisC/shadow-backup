using Grpc.Core;
using Grpc.Net.Client;

using ShadowBackup.Contracts;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// Stands in for the tray app of one session: opens <c>Presence.ReportIdle</c> over the real pipe and sends the idle
/// times a test chooses. Disposing it closes the stream, as the tray app does when it exits.
/// </summary>
internal sealed class FakeIdleReporter : IAsyncDisposable
{
    private readonly GrpcChannel _channel;
    private readonly AsyncClientStreamingCall<IdleReport, ReportIdleReply> _call;
    private bool _closed;

    public FakeIdleReporter(GrpcChannel channel, uint sessionId)
    {
        _channel = channel;
        SessionId = sessionId;
        _call = new Contracts.Presence.PresenceClient(channel).ReportIdle();
    }

    public uint SessionId { get; }

    /// <summary>Sends an idle report: the session has had no input for <paramref name="idle"/>.</summary>
    public Task ReportAsync(TimeSpan idle) =>
        _call.RequestStream.WriteAsync(new IdleReport { SessionId = SessionId, IdleSeconds = (uint)idle.TotalSeconds });

    /// <summary>Closes the stream, as the tray app does when it exits.</summary>
    public async Task CloseAsync()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        await _call.RequestStream.CompleteAsync();
        await _call.ResponseAsync;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await CloseAsync();
        }
        catch (RpcException)
        {
            // The service stopped first.
        }

        _call.Dispose();
        _channel.Dispose();
    }
}
