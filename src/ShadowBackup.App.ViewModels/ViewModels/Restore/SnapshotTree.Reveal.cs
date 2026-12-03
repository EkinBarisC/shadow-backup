namespace ShadowBackup.App.ViewModels;

/// <summary>Revealing a path in the tree: what opening a search result does.</summary>
public sealed partial class SnapshotTree
{
    /// <summary>
    /// Opens every folder above <paramref name="path"/> (a path in the snapshot shown, '\' separated), loading more
    /// pages of a folder until the next segment appears, and focuses the path's row. False when the path is not in the
    /// snapshot or a folder could not be read.
    /// </summary>
    public async Task<bool> RevealAsync(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var version = _version;
        var segments = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        TreeRow? row = null;
        var prefix = string.Empty;
        for (var i = 0; i < segments.Length; i++)
        {
            var parent = row;
            if (parent is { IsFolder: true, IsExpanded: false } && !await ExpandRowAsync(version, parent).ConfigureAwait(true))
            {
                return false;
            }

            prefix = i == 0 ? segments[0] : prefix + "\\" + segments[i];
            row = Find(prefix);
            while (row is null)
            {
                if (version != _version || Rows.FirstOrDefault(r => r.IsMore && r.Parent == parent) is not { } more)
                {
                    return false;
                }

                await LoadMoreCommand.ExecuteAsync(more).ConfigureAwait(true);
                if (Rows.Contains(more))
                {
                    return false;
                }

                row = Find(prefix);
            }
        }

        if (row is null || version != _version)
        {
            return false;
        }

        FocusedRow = row;
        return true;
    }
}
