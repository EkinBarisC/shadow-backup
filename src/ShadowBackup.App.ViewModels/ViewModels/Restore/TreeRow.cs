using CommunityToolkit.Mvvm.ComponentModel;

using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// One row of the flattened snapshot tree: a file, folder or link at its depth, or (<see cref="IsMore"/>) the row that
/// stands for a folder's entries not loaded yet.
/// </summary>
public sealed partial class TreeRow : ObservableObject
{
    internal TreeRow(TreeRow? parent, string path, SnapshotEntryType type)
    {
        Parent = parent;
        Path = path;
        Type = type;
        Depth = parent is null ? 0 : parent.Depth + 1;
        var separator = path.LastIndexOf('\\');
        Name = separator < 0 ? path : path[(separator + 1)..];
    }

    /// <summary>The folder row it sits under; <see langword="null"/> at the top level.</summary>
    public TreeRow? Parent { get; }

    /// <summary>The path inside the snapshot ('\' separated, top-level entry first); the folder's path for a "more" row.</summary>
    public string Path { get; }

    /// <summary>The last segment of <see cref="Path"/>, or the "more" row's text.</summary>
    public string Name { get; init; }

    public SnapshotEntryType Type { get; }

    /// <summary>How deep it is indented: 0 at the top level.</summary>
    public int Depth { get; }

    public bool IsFolder => Type == SnapshotEntryType.Dir;

    /// <summary>The row that loads the next page of its folder's entries when realized or activated.</summary>
    public bool IsMore { get; private init; }

    /// <summary>A file's size; <see langword="null"/> for folders and links.</summary>
    public long? Size { get; init; }

    public string SizeText { get; init; } = string.Empty;

    /// <summary>The last-write time, in the user's time zone, if stored.</summary>
    public DateTimeOffset? Modified { get; init; }

    public string ModifiedText { get; init; } = string.Empty;

    /// <summary>A file whose content differs from the previous snapshot of the same plan (or that it lacks).</summary>
    public bool IsChanged { get; init; }

    /// <summary>Where a "more" row continues: the Browse cursor of the next page.</summary>
    internal string Cursor { get; private init; } = string.Empty;

    [ObservableProperty]
    public partial bool IsExpanded { get; internal set; }

    [ObservableProperty]
    public partial bool IsLoading { get; internal set; }

    /// <summary>Selected for restore.</summary>
    [ObservableProperty]
    public partial bool IsChecked { get; internal set; }

    /// <summary>Whether <paramref name="ancestor"/> is this row's parent, grandparent, ...</summary>
    public bool IsUnder(TreeRow ancestor)
    {
        for (var row = Parent; row is not null; row = row.Parent)
        {
            if (row == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    internal static TreeRow More(TreeRow? folder, string cursor, string text) =>
        new(folder, folder is null ? string.Empty : folder.Path + "\\", SnapshotEntryType.Unspecified) { IsMore = true, Cursor = cursor, Name = text };
}
