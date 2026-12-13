using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

using Google.Protobuf;

using Grpc.Core;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.State;
using ShadowBackup.Service.Updates;

namespace ShadowBackup.Service.Rpc;

/// <summary>
/// <c>Diagnostics</c>: the Diagnostics bundle (ADR 0018). Everything in it is written from an allow-list of fields:
/// nothing that holds a secret (passwords, recovery keys, share credentials, DPAPI-protected keys and entropy) or file
/// contents is ever read into it. A standard user's bundle is limited to their own runs and leaves the service's logs
/// out, as those name every account's runs and paths.
/// </summary>
internal sealed partial class DiagnosticsRpc(StateDbContext db, ServiceSettings settings, UpdateChecker updates, TimeProvider time, ILogger<DiagnosticsRpc> logger)
    : Contracts.Diagnostics.DiagnosticsBase
{
    /// <summary>The most runs a bundle holds, newest first: enough history to diagnose, a bounded size.</summary>
    private const int RunLimit = 1000;

    private const int ChunkSize = 64 * 1024;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task CreateBundle(CreateBundleRequest request, IServerStreamWriter<BundleChunk> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var cancellationToken = context.CancellationToken;

        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            await WriteJsonAsync(archive, "environment.json", await EnvironmentAsync(caller, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            await WriteJsonAsync(archive, "runs.json", await RunsAsync(caller, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            if (caller.IsAdministrator)
            {
                await AddLogsAsync(archive, cancellationToken).ConfigureAwait(false);
                await WriteJsonAsync(archive, "updates.json", UpdatesOf(await updates.StatusAsync(cancellationToken).ConfigureAwait(false)), cancellationToken)
                    .ConfigureAwait(false);
                await AddNewestInstallLogAsync(archive, cancellationToken).ConfigureAwait(false);
            }
        }

        LogBundleCreated(logger, caller.Sid.Value, caller.IsAdministrator, zip.Length);
        zip.Position = 0;
        var buffer = new byte[ChunkSize];
        int read;
        while ((read = await zip.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await responseStream.WriteAsync(new BundleChunk { Data = ByteString.CopyFrom(buffer, 0, read) }, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<object> EnvironmentAsync(Caller caller, CancellationToken cancellationToken)
    {
        var migrations = await db.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false);
        var repositories = await db.Repositories.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return new
        {
            CreatedAt = time.GetUtcNow(),
            Service = new
            {
                Version = ServiceInfoRpc.ProductVersion,
                ProtocolVersion = ServiceProtocol.Version,
                Runtime = RuntimeInformation.FrameworkDescription,
                ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            },
            Os = new
            {
                Description = RuntimeInformation.OSDescription,
                Version = Environment.OSVersion.Version.ToString(),
                Architecture = RuntimeInformation.OSArchitecture.ToString(),
                ProcessorCount = Environment.ProcessorCount,
            },
            Caller = new { Sid = caller.Sid.Value, caller.IsAdministrator },
            Settings = new
            {
                settings.PipeName,
                settings.DataDirectory,
                settings.LogDirectory,
                settings.VssStateDirectory,
            },
            State = new { SchemaVersion = migrations.LastOrDefault() ?? string.Empty },

            // The registrations every member can list (Repositories.List): whether secrets are stored, never the secrets.
            Repositories = repositories.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(r => new
            {
                r.Id,
                r.Name,
                DestinationKind = r.DestinationKind.ToString(),
                r.Path,
                KeyStored = r.ProtectedMasterKey is not null,
                HasShareCredential = r.ProtectedShareCredential is not null,
                r.OwnerSid,
                r.AddedAt,
            }),
        };
    }

    /// <summary>The caller's runs (every run for an administrator), newest first, each with its warnings.</summary>
    private async Task<object> RunsAsync(Caller caller, CancellationToken cancellationToken)
    {
        var runs = await db.Runs.AsNoTracking()
            .VisibleTo(caller)
            .OrderByDescending(r => r.StartedAt)
            .Take(RunLimit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var ids = runs.Select(r => r.Id).ToList();
        var warnings = (await db.RunWarnings.AsNoTracking()
                .Where(w => ids.Contains(w.RunId))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false))
            .ToLookup(w => w.RunId);

        return runs.Select(run => new
        {
            run.Id,
            Kind = run.Kind.ToString(),
            Status = run.Status.ToString(),
            run.Trigger,
            run.OwnerSid,
            run.RepositoryId,
            run.RepositoryName,
            run.PlanId,
            run.PlanName,
            run.Sources,
            run.TargetPath,
            run.StartedAt,
            run.EndedAt,
            run.SnapshotId,
            run.Error,
            run.WarningCount,
            run.Files,
            run.Dirs,
            run.BytesRead,
            run.BytesAdded,
            run.BytesWritten,
            run.FilesSkipped,
            run.FilesKeptBoth,
            run.FilesFailed,
            run.Packs,
            run.PacksDataRead,
            run.ProblemsFound,
            run.PacksDeleted,
            run.PacksRepacked,
            run.BytesFreed,
            run.SnapshotsKept,
            run.SnapshotsRemoved,
            run.DurationMs,
            Warnings = warnings[run.Id].OrderBy(w => w.Sequence).Select(w => new { w.Path, w.Message }),
        });
    }

    /// <summary>The update status (<c>Updates.GetStatus</c>), field by field.</summary>
    private static object UpdatesOf(UpdateStatus status) => new
    {
        status.RunningVersion,
        status.Enabled,
        LastCheckedAt = status.LastCheckedAt?.ToDateTimeOffset(),
        status.LastError,
        status.LastErrorCode,
        status.Checking,
        Available = status.Available is { } available
            ? new
            {
                available.Version,
                PublishedAt = available.PublishedAt?.ToDateTimeOffset(),
                available.ReleaseNotesUrl,
                available.AssetName,
                available.AssetSize,
            }
            : null,
        status.DownloadedPath,
    };

    /// <summary>
    /// The newest msiexec log of an app-started update (the Updates folder's newest <c>*.log</c>), as
    /// <c>updates/&lt;name&gt;</c>.
    /// </summary>
    private async Task AddNewestInstallLogAsync(ZipArchive archive, CancellationToken cancellationToken)
    {
        var newest = Directory.Exists(settings.UpdatesDirectory)
            ? new DirectoryInfo(settings.UpdatesDirectory).EnumerateFiles("*.log").MaxBy(file => file.LastWriteTimeUtc)
            : null;
        if (newest is not null)
        {
            await AddFileAsync(archive, newest.FullName, $"updates/{newest.Name}", cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The service's rolling log files, as <c>logs/&lt;name&gt;</c>; read while the logger still writes the newest.</summary>
    private async Task AddLogsAsync(ZipArchive archive, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(settings.LogDirectory))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(settings.LogDirectory, "*.log").Order(StringComparer.OrdinalIgnoreCase))
        {
            await AddFileAsync(archive, path, $"logs/{Path.GetFileName(path)}", cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Copies <paramref name="path"/> into the bundle as <paramref name="name"/>; read while it may still be written.</summary>
    private async Task AddFileAsync(ZipArchive archive, string path, string name, CancellationToken cancellationToken)
    {
        try
        {
            var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await using (source.ConfigureAwait(false))
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                var target = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
                await using (target.ConfigureAwait(false))
                {
                    await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Rolled away (deleted by retention) while the bundle was made.
            LogLogUnreadable(logger, path, ex.Message);
        }
    }

    private static async Task WriteJsonAsync(ZipArchive archive, string name, object value, CancellationToken cancellationToken)
    {
        var target = await archive.CreateEntry(name, CompressionLevel.Optimal).OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (target.ConfigureAwait(false))
        {
            await JsonSerializer.SerializeAsync(target, value, value.GetType(), Json, cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Created a diagnostics bundle for {CallerSid} (administrator: {IsAdministrator}), {Bytes} bytes")]
    private static partial void LogBundleCreated(ILogger logger, string callerSid, bool isAdministrator, long bytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Left log file {Path} out of a diagnostics bundle: {Reason}")]
    private static partial void LogLogUnreadable(ILogger logger, string path, string reason);
}
