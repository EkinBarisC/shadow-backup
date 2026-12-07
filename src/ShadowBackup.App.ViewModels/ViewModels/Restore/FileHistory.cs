using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>A snapshot that holds a version of the file.</summary>
/// <param name="Id">The full snapshot ID.</param>
/// <param name="Time">When it was taken, in the user's time zone.</param>
/// <param name="TimeText">The date and time, as shown.</param>
/// <param name="Path">The file's path in the snapshot, as stored.</param>
/// <param name="Sources">The snapshot's sources, fully qualified: where "original location" puts the file back.</param>
public sealed record HistorySnapshot(string Id, DateTimeOffset Time, string TimeText, string Path, IReadOnlyList<string> Sources);

/// <summary>One distinct content of the file, and the snapshots that hold it (oldest first).</summary>
/// <param name="Fingerprint">The content fingerprint: equal for two versions exactly when their content is.</param>
/// <param name="Size">The file's size.</param>
/// <param name="SizeText">The size, as shown.</param>
/// <param name="Modified">The last-write time in the earliest snapshot that holds it, in the user's time zone, if stored.</param>
/// <param name="ModifiedText">The last-write time, as shown.</param>
/// <param name="SnapshotsText">How many snapshots hold it, as shown.</param>
/// <param name="Snapshots">The snapshots that hold it, oldest first.</param>
public sealed record FileVersionItem(
    string Fingerprint,
    long Size,
    string SizeText,
    DateTimeOffset? Modified,
    string ModifiedText,
    string SnapshotsText,
    IReadOnlyList<HistorySnapshot> Snapshots)
{
    /// <summary>The newest snapshot that holds it: the one a restore or "open" reads it from.</summary>
    public HistorySnapshot Newest => Snapshots[^1];

    /// <summary>Its size and how many snapshots hold it, on one line.</summary>
    public string DetailsText => string.Join(" · ", new[] { SizeText, SnapshotsText }.Where(part => part.Length > 0));

    /// <summary>What a screen reader says for it: when it was last modified, its size and how many snapshots hold it.</summary>
    public string Description => string.Join(", ", new[] { ModifiedText, SizeText, SnapshotsText }.Where(part => part.Length > 0));
}

/// <summary>
/// File history: every distinct version (by content) of one file across the snapshots the caller may see, oldest
/// first, read through <c>Snapshots.FileHistory</c>. Shown from the tree or a search result.
/// </summary>
public sealed partial class FileHistory : ObservableObject
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly TimeProvider _time;
    private int _version;

    public FileHistory(ServiceSession session, IStrings strings, TimeProvider time)
    {
        _session = session;
        _strings = strings;
        _time = time;
    }

    /// <summary>The repository (ID) whose snapshots the history covers.</summary>
    public string? Repository { get; private set; }

    /// <summary>The file's path inside the snapshots; empty while no history is shown.</summary>
    [ObservableProperty]
    public partial string Path { get; private set; } = string.Empty;

    /// <summary>The versions, oldest first.</summary>
    public ObservableCollection<FileVersionItem> Versions { get; } = [];

    /// <summary>The version picked in the list.</summary>
    [ObservableProperty]
    public partial FileVersionItem? SelectedVersion { get; set; }

    /// <summary>Whether the history is being read.</summary>
    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    /// <summary>Some snapshots are not indexed yet, so the history was read more slowly (never wrongly).</summary>
    [ObservableProperty]
    public partial bool IndexBuilding { get; private set; }

    /// <summary>Why the history could not be read; empty when it could.</summary>
    [ObservableProperty]
    public partial string Error { get; private set; } = string.Empty;

    /// <summary>Reads the history of <paramref name="path"/> in <paramref name="repository"/>.</summary>
    public async Task ShowAsync(string repository, string path)
    {
        var version = ++_version;
        Repository = repository;
        Path = path;
        Versions.Clear();
        SelectedVersion = null;
        Error = string.Empty;
        IndexBuilding = false;
        IsLoading = true;
        try
        {
            var client = new Contracts.Snapshots.SnapshotsClient(_session.Channel);
            var history = client.FileHistoryAsync(new FileHistoryRequest { Repository = repository, Path = path }).ResponseAsync;
            var snapshots = client.ListAsync(new ListSnapshotsRequest { Repository = repository }).ResponseAsync;
            var reply = await history.ConfigureAwait(true);
            var sources = (await snapshots.ConfigureAwait(true)).Snapshots.ToDictionary(s => s.Id, s => (IReadOnlyList<string>)[.. s.Paths], StringComparer.Ordinal);
            if (version != _version)
            {
                return;
            }

            var zone = _time.LocalTimeZone;
            foreach (var found in reply.Versions)
            {
                var modified = found.Mtime is { } mtime ? TimeZoneInfo.ConvertTime(mtime.ToDateTimeOffset(), zone) : (DateTimeOffset?)null;
                var holders = found.Snapshots.Select(s =>
                {
                    var time = TimeZoneInfo.ConvertTime(s.Time.ToDateTimeOffset(), zone);
                    return new HistorySnapshot(s.Id, time, TimeText.DateTime(time), s.Path, sources.GetValueOrDefault(s.Id) ?? []);
                }).ToList();
                Versions.Add(new FileVersionItem(
                    found.Fingerprint,
                    found.Size,
                    SizeText.Of(_strings, found.Size),
                    modified,
                    modified is { } local ? TimeText.DateTime(local) : string.Empty,
                    holders.Count == 1 ? _strings.Text("History_InOneSnapshot") : _strings.Format("History_InSnapshots", holders.Count),
                    holders));
            }

            SelectedVersion = Versions.LastOrDefault();
            IndexBuilding = reply.IndexBuilding;
        }
        catch (RpcException ex)
        {
            if (version == _version)
            {
                Error = _strings.Format("History_LoadFailed", ServiceText.Of(_strings, ex));
            }
        }
        finally
        {
            if (version == _version)
            {
                IsLoading = false;
            }
        }
    }
}
