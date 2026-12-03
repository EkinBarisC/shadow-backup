using Vss.Net;

namespace ShadowBackup.Windows;

/// <summary>
/// The sources of one backup Run read from a single VSS shadow copy set covering all of their volumes, taken at one
/// moment (ADR 0010). It builds the <see cref="BackupRequest.SourceView"/> that maps each source into the set; the
/// snapshot still records the original paths. Disposing deletes the set. When VSS is unavailable or fails, or a source
/// is not on a local volume, those sources are read live and a warning says why, so the run completes with warnings.
/// </summary>
public sealed class ShadowCopySources : IAsyncDisposable
{
    private const string ReadLive = "Read the live files, not a shadow copy, so files in use may be skipped or inconsistent";

    private readonly VssSnapshotSet? _set;

    private ShadowCopySources(VssSnapshotSet? set, Dictionary<string, string> view, bool everySource, List<RunWarning> warnings)
    {
        _set = set;
        View = view;
        IsShadowCopy = everySource;
        Warnings = warnings;
    }

    /// <summary>For each source read from the shadow copy, its path inside the set; sources read live are missing.</summary>
    public IReadOnlyDictionary<string, string> View { get; }

    /// <summary>Whether every source is read from the shadow copy.</summary>
    public bool IsShadowCopy { get; }

    /// <summary>Why sources are read live; empty when <see cref="IsShadowCopy"/>.</summary>
    public IReadOnlyList<RunWarning> Warnings { get; }

    /// <summary>
    /// Backs up <paramref name="request"/>'s sources from a shadow copy set taken for this run, deleted when the run
    /// ends (also when it fails or is cancelled). See <see cref="Repository.BackupAsync(BackupRequest, IProgress{BackupProgress}?, CancellationToken)"/>.
    /// </summary>
    public static async Task<BackupResult> BackupAsync(
        Repository repository,
        VssRequester requester,
        BackupRequest request,
        IProgress<BackupProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(request);
        var sources = await TakeAsync(requester, request.Sources, cancellationToken).ConfigureAwait(false);
        await using (sources.ConfigureAwait(false))
        {
            return await repository.BackupAsync(sources.ApplyTo(request), progress, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Takes one shadow copy set for the volumes of <paramref name="sources"/>. Never fails because of VSS: sources it
    /// cannot cover are read live, with a warning.
    /// </summary>
    /// <exception cref="OperationCanceledException">Cancelled while the set was being taken (it is deleted).</exception>
    public static async Task<ShadowCopySources> TakeAsync(VssRequester requester, IReadOnlyList<string> sources, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requester);
        ArgumentNullException.ThrowIfNull(sources);
        var warnings = new List<RunWarning>();
        var local = new List<string>();
        foreach (var source in sources)
        {
            if (IsOnLocalVolume(source))
            {
                local.Add(Path.GetFullPath(source));
            }
            else
            {
                warnings.Add(new RunWarning(source, WarningCodes.ReadLiveNotLocal, $"{ReadLive}: it is not on a local volume."));
            }
        }

        var view = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (local.Count == 0)
        {
            return new ShadowCopySources(null, view, everySource: false, warnings);
        }

        VssSnapshotSet set;
        try
        {
            set = await requester.CreateSnapshotSetAsync(local, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is VssException or IOException or UnauthorizedAccessException)
        {
            warnings.Insert(0, new RunWarning(null, WarningCodes.ReadLive, $"{ReadLive}: {ex.Message}", ex.Message));
            return new ShadowCopySources(null, view, everySource: false, warnings);
        }

        foreach (var source in local)
        {
            view[source] = set.MapPath(source);
        }

        return new ShadowCopySources(set, view, everySource: warnings.Count == 0, warnings);
    }

    /// <summary>
    /// <paramref name="request"/> reading its sources through <see cref="View"/>, marked as a shadow copy when every
    /// source is read from one, with <see cref="Warnings"/> added to its source warnings.
    /// </summary>
    public BackupRequest ApplyTo(BackupRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request with
        {
            SourceView = View,
            ShadowCopy = IsShadowCopy,
            SourceWarnings = [.. request.SourceWarnings, .. Warnings],
        };
    }

    /// <summary>Deletes the shadow copy set. Never throws: a set that cannot be deleted is left for orphan cleanup.</summary>
    public ValueTask DisposeAsync() => _set?.DisposeAsync() ?? ValueTask.CompletedTask;

    /// <summary>A path on a drive of this PC (<c>C:\...</c>), not a share (<c>\\server\share</c>) or device path.</summary>
    private static bool IsOnLocalVolume(string path) =>
        Path.IsPathFullyQualified(Path.GetFullPath(path)) && Path.GetPathRoot(Path.GetFullPath(path)) is [_, ':', ..];
}
