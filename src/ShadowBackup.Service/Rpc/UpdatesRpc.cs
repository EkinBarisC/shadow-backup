using Grpc.Core;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Updates;

namespace ShadowBackup.Service.Rpc;

/// <summary>
/// <c>Updates</c>: the Update check's status, "Check now", turning it on or off for the PC, and "Update now"'s verified
/// download (ADR 0017).
/// </summary>
internal sealed class UpdatesRpc(UpdateChecker updates, UpdateDownloader downloads) : Contracts.Updates.UpdatesBase
{
    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override Task<UpdateStatus> GetStatus(GetUpdateStatusRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return updates.StatusAsync(context.CancellationToken);
    }

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override Task<UpdateStatus> CheckNow(CheckForUpdatesRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return updates.CheckNowAsync(context.CancellationToken);
    }

    [AuthorizeCaller(CallerRequirement.Administrator, Action = "Turning the update check on or off")]
    public override Task<UpdateStatus> SetEnabled(SetUpdateCheckEnabledRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return updates.SetEnabledAsync(request.Enabled, context.CancellationToken);
    }

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task Download(DownloadUpdateRequest request, IServerStreamWriter<UpdateDownloadProgress> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        await downloads.DownloadAsync(progress => responseStream.WriteAsync(progress, context.CancellationToken), context.CancellationToken).ConfigureAwait(false);
    }
}
