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

    /// <param name="volume">The drive.</param>
    /// <param name="repositoryPath">The repository of this PC already on it; <see langword="null"/> for none.</param>
    /// <param name="neededBytes">What the folders to back up hold, when known; the drive is too small below it, else below <see cref="SmallDriveFloorBytes"/>.</param>
    /// <param name="strings">The UI language.</param>
    internal DriveChoice(Volume volume, string? repositoryPath, long? neededBytes, IStrings strings)
    {
        Root = volume.Root;
        Label = volume.Label;
        Name = volume.Root.TrimEnd('\\');
        IsRemovable = volume.IsRemovable;
        FreeText = strings.Format("Setup_Destination_Free", SizeText.Of(strings, volume.FreeBytes), SizeText.Of(strings, volume.TotalBytes));
        KindText = strings.Text(volume.IsRemovable ? "Setup_Destination_Removable" : "Setup_Destination_Fixed");
        HoldsRepository = repositoryPath is not null;
        var tooSmall = HoldsRepository ? string.Empty : TooSmallText(volume.FreeBytes, neededBytes, strings);
        IsTooSmall = tooSmall.Length > 0;
        Note = repositoryPath is not null ? strings.Format("AddRepository_Drive_HoldsRepository", repositoryPath)
            : IsTooSmall ? tooSmall
            : KindText;
    }

    /// <summary>
    /// "Too small: only {free} free…" when <paramref name="freeBytes"/> is below what a first backup needs: the folders to
    /// back up (<paramref name="neededBytes"/>) when known, else <see cref="SmallDriveFloorBytes"/>; empty when it is not.
    /// Drives and shares alike.
    /// </summary>
    internal static string TooSmallText(long freeBytes, long? neededBytes, IStrings strings) =>
        freeBytes >= (neededBytes ?? SmallDriveFloorBytes) ? string.Empty
        : neededBytes is { } needed ? strings.Format("AddRepository_TooSmall_ForSources", SizeText.Of(strings, freeBytes), SizeText.Of(strings, needed))
        : strings.Format("AddRepository_Drive_TooSmall", SizeText.Of(strings, freeBytes));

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

    /// <summary>Its free space is below what the folders to back up hold (when known, else <see cref="SmallDriveFloorBytes"/>): the first backup may not fit.</summary>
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
