using CommunityToolkit.Mvvm.ComponentModel;

using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// One row of the flattened snapshot tree: a file, folder or link at its depth, or (<see cref="IsMore"/>) the row that
/// stands for a folder's entries not loaded yet.
/// </summary>
public sealed partial class TreeRow : ObservableObject
{
    private readonly IStrings _strings;

    internal TreeRow(TreeRow? parent, string path, SnapshotEntryType type, IStrings strings)
    {
        _strings = strings;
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

    /// <summary>
    /// What Narrator says for the row: its name, kind, whether it is open and checked, changed, its size and date, as
    /// the row shows them ("sub, Folder, Expanded, Checked"). Raised again when the row is opened, closed or checked.
    /// </summary>
    public string AccessibleName
    {
        get
        {
            if (IsMore)
            {
                return Name;
            }

            List<string> parts = [Name, _strings.Text(KindKey)];
            if (IsFolder)
            {
                parts.Add(_strings.Text(IsExpanded ? "Restore_Row_Expanded" : "Restore_Row_Collapsed"));
            }

            if (IsChecked)
            {
                parts.Add(_strings.Text("Restore_Row_Checked"));
            }

            if (IsChanged)
            {
                parts.Add(_strings.Text("Restore_Row_Changed"));
            }

            parts.AddRange(new[] { SizeText, ModifiedText }.Where(text => text.Length > 0));
            return string.Join(", ", parts);
        }
    }

    private string KindKey => Type switch
    {
        SnapshotEntryType.Dir => "Restore_Row_Folder",
        SnapshotEntryType.Symlink or SnapshotEntryType.Junction => "Restore_Row_Link",
        _ => "Restore_Row_File",
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    public partial bool IsExpanded { get; internal set; }

    [ObservableProperty]
    public partial bool IsLoading { get; internal set; }

    /// <summary>Selected for restore.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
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

    internal static TreeRow More(TreeRow? folder, string cursor, IStrings strings) =>
        new(folder, folder is null ? string.Empty : folder.Path + "\\", SnapshotEntryType.Unspecified, strings)
        {
            IsMore = true,
            Cursor = cursor,
            Name = strings.Text("Restore_LoadMore"),
        };
}
