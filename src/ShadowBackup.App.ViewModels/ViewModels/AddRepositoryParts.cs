using ShadowBackup.App.Shell;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// A connected drive offered as the new repository's destination: its label and free space, and why it is a poor
/// choice when it is: too small, or already holding a repository of this PC (then it cannot be chosen at all).
/// </summary>
public sealed class DriveChoice
{
    /// <summary>Below this much free space a drive is "too small": what a first backup of a typical user's files takes.</summary>
    public const long SmallDriveFloorBytes = 32L * 1024 * 1024 * 1024;

    internal DriveChoice(Volume volume, string? repositoryPath, IStrings strings)
    {
        Root = volume.Root;
        Label = volume.Label;
        Name = volume.Root.TrimEnd('\\');
        IsRemovable = volume.IsRemovable;
        FreeText = strings.Format("Setup_Destination_Free", SizeText.Of(strings, volume.FreeBytes), SizeText.Of(strings, volume.TotalBytes));
        KindText = strings.Text(volume.IsRemovable ? "Setup_Destination_Removable" : "Setup_Destination_Fixed");
        HoldsRepository = repositoryPath is not null;
        IsTooSmall = !HoldsRepository && volume.FreeBytes < SmallDriveFloorBytes;
        Note = repositoryPath is not null ? strings.Format("AddRepository_Drive_HoldsRepository", repositoryPath)
            : IsTooSmall ? strings.Format("AddRepository_Drive_TooSmall", SizeText.Of(strings, volume.FreeBytes))
            : KindText;
    }

    /// <summary>The drive's root folder (<c>E:\</c>).</summary>
    public string Root { get; }

    /// <summary>The root without its trailing separator (<c>E:</c>).</summary>
    public string Name { get; }

    /// <summary>The volume label; empty when it has none.</summary>
    public string Label { get; }

    public bool IsRemovable { get; }

    /// <summary>"Removable disk" or "Disk in this PC".</summary>
    public string KindText { get; }

    /// <summary>Its free and total space, in words.</summary>
    public string FreeText { get; }

    /// <summary>Its free space is below <see cref="SmallDriveFloorBytes"/>: the first backup may not fit.</summary>
    public bool IsTooSmall { get; }

    /// <summary>A repository of this PC is already on it: a second copy belongs on another disk.</summary>
    public bool HoldsRepository { get; }

    /// <summary>Whether a new repository can go on it.</summary>
    public bool IsSelectable => !HoldsRepository;

    /// <summary>The line under the drive: why it is flagged, else its kind.</summary>
    public string Note { get; }

    public override string ToString() => Label.Length > 0 ? $"{Name} {Label}" : Name;

    /// <summary>Whether <paramref name="path"/> lies on the drive at <paramref name="root"/>.</summary>
    internal static bool IsOn(string path, string root)
    {
        var withSeparator = root.EndsWith('\\') ? root : root + '\\';
        return path.StartsWith(withSeparator, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }
}
