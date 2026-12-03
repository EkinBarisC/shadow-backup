using Grpc.Core;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Scheduling;

namespace ShadowBackup.Service.Rpc;

/// <summary><c>Presence</c>: the tray apps' idle reports, which the wait-for-idle condition is built on (ADR 0020).</summary>
internal sealed partial class PresenceRpc(IdleReports reports, IHostApplicationLifetime lifetime, ILogger<PresenceRpc> logger) : Contracts.Presence.PresenceBase
{
    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task<ReportIdleReply> ReportIdle(IAsyncStreamReader<IdleReport> requestStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(requestStream);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);

        // The stream ends when the service stops, so stopping never waits for reporters; they reconnect.
        using var reporting = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, lifetime.ApplicationStopping);
        using var reporter = reports.Connect(caller.Sid.Value);
        LogReporterConnected(logger, caller.Sid.Value);
        try
        {
            await foreach (var report in requestStream.ReadAllAsync(reporting.Token).ConfigureAwait(false))
            {
                reporter.Report(report.SessionId, TimeSpan.FromSeconds(report.IdleSeconds));
            }
        }
        catch (OperationCanceledException) when (reporting.IsCancellationRequested)
        {
            // The tray app went away, or the service stops.
        }
        catch (IOException)
        {
            // The tray app's process ended without closing the stream.
        }

        LogReporterGone(logger, caller.Sid.Value, reporter.SessionId);
        return new ReportIdleReply();
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "An idle reporter of {CallerSid} connected")]
    private static partial void LogReporterConnected(ILogger logger, string callerSid);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The idle reporter of {CallerSid} in session {SessionId} went away")]
    private static partial void LogReporterGone(ILogger logger, string callerSid, uint sessionId);
}
