using CommunityToolkit.Mvvm.ComponentModel;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App.ViewModels;

/// <summary>The steps of the setup wizard, in order.</summary>
public enum SetupStep
{
    Destination,
    Password,
    RecoveryKey,
    Sources,
    Schedule,
    FirstBackup,
}

/// <summary>The schedules the setup wizard offers.</summary>
public enum SetupSchedule
{
    /// <summary>Every hour: for a disk or share that is always there.</summary>
    Hourly,

    /// <summary>Every day at noon: with "when the drive is connected", for a removable disk.</summary>
    Daily,
}

/// <summary>How strong a new repository's password looks.</summary>
public enum PasswordStrength
{
    None,
    Weak,
    Fair,
    Strong,
}

/// <summary>A connected drive offered as the destination, with its free space; the system drive carries a warning.</summary>
public sealed class DestinationChoice
{
    internal DestinationChoice(Volume volume, IStrings strings)
    {
        Root = volume.Root;
        IsRemovable = volume.IsRemovable;
        IsSystem = volume.IsSystem;
        var drive = volume.Root.TrimEnd('\\');
        Title = volume.Label.Length > 0 ? strings.Format("Setup_Destination_Title", volume.Label, drive) : strings.Format("Setup_Destination_NoLabel", drive);
        FreeText = strings.Format("Setup_Destination_Free", RunText.Size(strings, volume.FreeBytes), RunText.Size(strings, volume.TotalBytes));
        KindText = strings.Text(volume.IsRemovable ? "Setup_Destination_Removable" : "Setup_Destination_Fixed");
        Warning = volume.IsSystem ? strings.Text("Setup_Destination_SystemWarning") : string.Empty;
    }

    /// <summary>The drive's root folder (<c>E:\</c>).</summary>
    public string Root { get; }

    public string Title { get; }

    /// <summary>Its free space, in words.</summary>
    public string FreeText { get; }

    /// <summary>"Removable disk" or "Fixed disk".</summary>
    public string KindText { get; }

    public bool IsRemovable { get; }

    /// <summary>Whether Windows runs from it.</summary>
    public bool IsSystem { get; }

    /// <summary>Why a backup on this drive protects less; empty when nothing to say.</summary>
    public string Warning { get; }

    public bool HasWarning => Warning.Length > 0;

    public override string ToString() => Title;
}

/// <summary>A folder the wizard backs up: a suggested known folder or one the user added; its size is measured in the background.</summary>
public sealed partial class SuggestedSource(string path, string note) : ObservableObject
{
    public string Path { get; } = path;

    /// <summary>The folder's name.</summary>
    public string Title { get; } = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    /// <summary>What to know about it (OneDrive skips online-only files); empty when nothing.</summary>
    public string Note { get; } = note;

    public bool HasNote => Note.Length > 0;

    [ObservableProperty]
    public partial bool IsSelected { get; set; } = true;

    /// <summary>Its size in words; empty while it is being measured.</summary>
    [ObservableProperty]
    public partial string SizeText { get; internal set; } = string.Empty;

    /// <summary>Why the service refused it; empty when it did not.</summary>
    [ObservableProperty]
    public partial string Error { get; internal set; } = string.Empty;
}
