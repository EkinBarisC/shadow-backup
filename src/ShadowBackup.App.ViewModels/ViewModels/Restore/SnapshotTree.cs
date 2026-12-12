using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// One snapshot as a flattened tree (ADR 0011): <see cref="Rows"/> is the list the view virtualizes, each row indented
/// by its depth. Expanding a folder reads its entries through <c>Snapshots.Browse</c> a page at a time and inserts them
/// below it; a "more" row stands for the rest until it is loaded. The keyboard of a tree (arrows expand, collapse and
/// move; space checks) is a set of commands on <see cref="FocusedRow"/>, so the view only maps keys to them.
/// </summary>
public sealed partial class SnapshotTree : ObservableObject
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly TimeProvider _time;
    private int _version;

    public SnapshotTree(ServiceSession session, IStrings strings, TimeProvider time)
    {
        _session = session;
        _strings = strings;
        _time = time;
    }

    /// <summary>The visible rows, top to bottom.</summary>
    public ObservableCollection<TreeRow> Rows { get; } = [];

    /// <summary>How many entries one Browse page holds.</summary>
    public uint PageSize { get; set; } = 500;

    /// <summary>The repository (ID) of the snapshot shown.</summary>
    public string? Repository { get; private set; }

    /// <summary>The full ID of the snapshot shown; <see langword="null"/> before one is.</summary>
    public string? SnapshotId { get; private set; }

    /// <summary>The row the keyboard acts on.</summary>
    [ObservableProperty]
    public partial TreeRow? FocusedRow { get; set; }

    /// <summary>The folder that holds <see cref="FocusedRow"/> (its path in the snapshot); empty at the top level.</summary>
    public string CurrentFolder => FocusedRow?.Parent?.Path ?? string.Empty;

    /// <summary>Whether the top level is being read.</summary>
    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    /// <summary>The service has not indexed the snapshot yet, so folders open more slowly (never wrongly).</summary>
    [ObservableProperty]
    public partial bool IndexBuilding { get; private set; }

    /// <summary>Why the snapshot or a folder could not be read; empty when it could.</summary>
    [ObservableProperty]
    public partial string Error { get; private set; } = string.Empty;

    /// <summary>How many rows are checked.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionText))]
    public partial int CheckedCount { get; private set; }

    /// <summary>The checked rows, as the browser's footer says them ("No items selected", "3 items selected").</summary>
    public string SelectionText => CheckedCount switch
    {
        0 => _strings.Text("Restore_Selected_None"),
        1 => _strings.Text("Restore_Selected_One"),
        var count => _strings.Format("Restore_Selected_Many", count),
    };

    /// <summary>
    /// The paths to restore: every checked row whose folder is not itself checked (a checked folder takes in all of its
    /// entries, loaded or not).
    /// </summary>
    public IReadOnlyList<string> CheckedPaths =>
        [.. Rows.Where(row => row.IsChecked && !row.IsMore && !HasCheckedAncestor(row)).Select(row => row.Path)];

    /// <summary>
    /// Shows snapshot <paramref name="snapshotId"/>. When another snapshot was shown, the folders open in it are opened
    /// again where they exist, the focus goes back to the same path (or its nearest folder), and the same paths stay
    /// checked: switching snapshots keeps the user in the folder they were in.
    /// </summary>
    public async Task ShowAsync(string repository, string? snapshotId)
    {
        var version = ++_version;
        var expanded = Rows.Where(row => row.IsExpanded).Select(row => row.Path).ToList();
        var focused = FocusedRow is { IsMore: false } focus ? focus.Path : FocusedRow?.Parent?.Path;
        var checkedPaths = Rows.Where(row => row.IsChecked && !row.IsMore).Select(row => row.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!string.Equals(repository, Repository, StringComparison.Ordinal))
        {
            expanded.Clear();
            focused = null;
            checkedPaths.Clear();
        }

        Repository = repository;
        SnapshotId = snapshotId;
        Clear();
        if (snapshotId is null)
        {
            return;
        }

        IsLoading = true;
        try
        {
            if (await LoadPageAsync(version, folder: null, cursor: string.Empty, more: null).ConfigureAwait(true) < 0)
            {
                return;
            }

            foreach (var path in expanded)
            {
                if (Find(path) is { IsFolder: true, IsExpanded: false } row &&
                    !await ExpandRowAsync(version, row).ConfigureAwait(true))
                {
                    return;
                }
            }

            foreach (var row in Rows.Where(row => checkedPaths.Contains(row.Path)))
            {
                row.IsChecked = true;
            }

            FocusedRow = NearestRow(focused) ?? Rows.FirstOrDefault();
        }
        finally
        {
            if (version == _version)
            {
                IsLoading = false;
            }
        }
    }

    /// <summary>
    /// <paramref name="repository"/>'s index is complete: the building note goes. Nothing is read again, since a browse
    /// reads the same entries from the index as from the repository (ADR 0012): the open folders, the pages loaded, the
    /// checks and the focus stay as they are.
    /// </summary>
    public void OnIndexComplete(string repository)
    {
        if (string.Equals(repository, Repository, StringComparison.Ordinal))
        {
            IndexBuilding = false;
        }
    }

    /// <summary>
    /// Right arrow: opens a closed folder; on an open folder, moves to its first entry. Without a row, the focused one.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ExpandAsync(TreeRow? row)
    {
        row ??= FocusedRow;
        if (row is not { IsFolder: true } || row.IsLoading)
        {
            return;
        }

        if (row.IsExpanded)
        {
            var index = Rows.IndexOf(row);
            if (index + 1 < Rows.Count && Rows[index + 1].Parent == row)
            {
                FocusedRow = Rows[index + 1];
            }

            return;
        }

        await ExpandRowAsync(_version, row).ConfigureAwait(true);
    }

    /// <summary>Left arrow: closes an open folder; on anything else, moves to its folder. Without a row, the focused one.</summary>
    [RelayCommand]
    private void Collapse(TreeRow? row)
    {
        row ??= FocusedRow;
        if (row is null)
        {
            return;
        }

        if (row.IsExpanded)
        {
            CollapseRow(row);
        }
        else if (row.Parent is not null)
        {
            FocusedRow = row.Parent;
        }
    }

    /// <summary>A click on a folder's chevron (or Enter): opens it if closed, closes it if open.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleExpandedAsync(TreeRow? row)
    {
        row ??= FocusedRow;
        if (row is not { IsFolder: true } || row.IsLoading)
        {
            return;
        }

        FocusedRow = row;
        if (row.IsExpanded)
        {
            CollapseRow(row);
        }
        else
        {
            await ExpandRowAsync(_version, row).ConfigureAwait(true);
        }
    }

    /// <summary>Loads the next page in place of a "more" row.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task LoadMoreAsync(TreeRow? row)
    {
        row ??= FocusedRow;
        if (row is not { IsMore: true } || row.IsLoading || !Rows.Contains(row))
        {
            return;
        }

        row.IsLoading = true;
        var start = await LoadPageAsync(_version, row.Parent, row.Cursor, row).ConfigureAwait(true);
        if (start >= 0)
        {
            // The focus goes to the first entry of the page, which took the "more" row's place.
            var focused = FocusedRow == row;
            Rows.Remove(row);
            if (focused)
            {
                FocusedRow = start < Rows.Count ? Rows[start] : Rows.LastOrDefault();
            }
        }
        else
        {
            row.IsLoading = false;
        }
    }

    /// <summary>Up arrow.</summary>
    [RelayCommand]
    private void MoveUp() => MoveTo(FocusedRow is null ? 0 : Rows.IndexOf(FocusedRow) - 1);

    /// <summary>Down arrow; moving onto a "more" row loads the next page.</summary>
    [RelayCommand]
    private void MoveDown() => MoveTo(FocusedRow is null ? 0 : Rows.IndexOf(FocusedRow) + 1);

    /// <summary>Home.</summary>
    [RelayCommand]
    private void MoveToFirst() => MoveTo(0);

    /// <summary>End.</summary>
    [RelayCommand]
    private void MoveToLast() => MoveTo(Rows.Count - 1);

    /// <summary>Space: checks or unchecks a row for restore (a folder with every entry below it). Without a row, the focused one.</summary>
    [RelayCommand]
    private void ToggleChecked(TreeRow? row)
    {
        row ??= FocusedRow;
        if (row is null || row.IsMore)
        {
            return;
        }

        var value = !row.IsChecked;
        row.IsChecked = value;
        var index = Rows.IndexOf(row);
        for (var i = index + 1; i < Rows.Count && Rows[i].IsUnder(row); i++)
        {
            Rows[i].IsChecked = value;
        }

        if (!value)
        {
            // A folder is no longer wholly selected once one of its entries is not.
            for (var parent = row.Parent; parent is not null; parent = parent.Parent)
            {
                parent.IsChecked = false;
            }
        }

        UpdateCheckedCount();
    }

    /// <summary>Unchecks every row.</summary>
    [RelayCommand]
    private void ClearChecked()
    {
        foreach (var row in Rows.Where(row => row.IsChecked))
        {
            row.IsChecked = false;
        }

        UpdateCheckedCount();
    }

    partial void OnFocusedRowChanged(TreeRow? value)
    {
        OnPropertyChanged(nameof(CurrentFolder));
        if (value is { IsMore: true })
        {
            LoadMoreCommand.Execute(value);
        }
    }

    private void MoveTo(int index)
    {
        if (Rows.Count > 0)
        {
            FocusedRow = Rows[Math.Clamp(index, 0, Rows.Count - 1)];
        }
    }

    private void Clear()
    {
        Rows.Clear();
        FocusedRow = null;
        IndexBuilding = false;
        Error = string.Empty;
        UpdateCheckedCount();
    }

    private async Task<bool> ExpandRowAsync(int version, TreeRow row)
    {
        row.IsLoading = true;
        try
        {
            if (await LoadPageAsync(version, row, string.Empty, more: null).ConfigureAwait(true) < 0)
            {
                return false;
            }

            row.IsExpanded = true;
            return true;
        }
        finally
        {
            row.IsLoading = false;
        }
    }

    private void CollapseRow(TreeRow row)
    {
        var index = Rows.IndexOf(row);
        var end = index + 1;
        while (end < Rows.Count && Rows[end].IsUnder(row))
        {
            end++;
        }

        if (FocusedRow is { } focused && focused.IsUnder(row))
        {
            FocusedRow = row;
        }

        for (var i = end - 1; i > index; i--)
        {
            Rows.RemoveAt(i);
        }

        row.IsExpanded = false;
        UpdateCheckedCount();
    }

    /// <summary>
    /// Reads one page of <paramref name="folder"/>'s entries (the top level for <see langword="null"/>) and inserts them
    /// before the "more" row <paramref name="more"/> (right below the folder for the first page), with a new "more" row
    /// after them when the folder has more. The index of the page's first row; -1 when the page could not be read or the
    /// rows changed meanwhile.
    /// </summary>
    private async Task<int> LoadPageAsync(int version, TreeRow? folder, string cursor, TreeRow? more)
    {
        BrowseSnapshotReply reply;
        try
        {
            reply = await new Contracts.Snapshots.SnapshotsClient(_session.Channel).BrowseAsync(new BrowseSnapshotRequest
            {
                Repository = Repository,
                Snapshot = SnapshotId,
                Path = folder?.Path ?? string.Empty,
                PageSize = PageSize,
                Cursor = cursor,
            }).ConfigureAwait(true);
        }
        catch (RpcException ex)
        {
            if (version == _version)
            {
                Error = _strings.Format("Restore_BrowseFailed", ServiceText.Of(_strings, ex));
            }

            return -1;
        }

        if (version != _version || (folder is not null && !Rows.Contains(folder)) || (more is not null && !Rows.Contains(more)))
        {
            return -1;
        }

        var start = more is not null ? Rows.IndexOf(more) : folder is not null ? Rows.IndexOf(folder) + 1 : 0;
        var index = start;

        IndexBuilding = reply.IndexBuilding;
        Error = string.Empty;
        var inherit = folder?.IsChecked == true;
        var zone = _time.LocalTimeZone;
        foreach (var entry in reply.Entries)
        {
            var modified = entry.Mtime is { } mtime ? TimeZoneInfo.ConvertTime(mtime.ToDateTimeOffset(), zone) : (DateTimeOffset?)null;
            Rows.Insert(index++, new TreeRow(folder, entry.Path, entry.Type, _strings)
            {
                Size = entry.HasSize ? entry.Size : null,
                SizeText = entry.HasSize ? SizeText.Of(_strings, entry.Size) : string.Empty,
                Modified = modified,
                ModifiedText = modified is { } time ? TimeText.DateTime(time) : string.Empty,
                IsChanged = entry.Changed,
                IsChecked = inherit,
            });
        }

        if (reply.NextCursor.Length > 0)
        {
            Rows.Insert(index, TreeRow.More(folder, reply.NextCursor, _strings));
        }

        UpdateCheckedCount();
        return start;
    }

    private TreeRow? Find(string path) => Rows.FirstOrDefault(row => !row.IsMore && string.Equals(row.Path, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>The row of <paramref name="path"/>, or of its nearest folder that is shown.</summary>
    private TreeRow? NearestRow(string? path)
    {
        while (!string.IsNullOrEmpty(path))
        {
            if (Find(path) is { } row)
            {
                return row;
            }

            var separator = path.LastIndexOf('\\');
            path = separator < 0 ? null : path[..separator];
        }

        return null;
    }

    private static bool HasCheckedAncestor(TreeRow row)
    {
        for (var parent = row.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent.IsChecked)
            {
                return true;
            }
        }

        return false;
    }

    private void UpdateCheckedCount() => CheckedCount = Rows.Count(row => row.IsChecked && !row.IsMore);
}
