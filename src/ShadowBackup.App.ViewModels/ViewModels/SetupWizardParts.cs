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

/// <summary>Where a step stands on the wizard's step rail.</summary>
public enum SetupStepState
{
    /// <summary>Still to come.</summary>
    Coming,

    /// <summary>The step shown.</summary>
    Current,

    /// <summary>Gone through; the rail sums up what it decided.</summary>
    Done,
}

/// <summary>A step on the wizard's rail: its number, name, state and, once done, what it decided ("Strong", "2 folders, 9 GB").</summary>
public sealed partial class SetupStepItem(SetupStep step, int number, string name) : ObservableObject
{
    public SetupStep Step { get; } = step;

    public int Number { get; } = number;

    /// <summary>The number shown in the step's badge.</summary>
    public string NumberText => Number.ToString(System.Globalization.CultureInfo.CurrentCulture);

    public string Name { get; } = name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDone), nameof(IsCurrent), nameof(IsComing))]
    public partial SetupStepState State { get; internal set; }

    /// <summary>What the step decided; empty until it is done, and for a step with nothing to sum up.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDecision))]
    public partial string Decision { get; internal set; } = string.Empty;

    public bool HasDecision => Decision.Length > 0;

    public bool IsDone => State == SetupStepState.Done;

    public bool IsCurrent => State == SetupStepState.Current;

    public bool IsComing => State == SetupStepState.Coming;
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

/// <summary>How well a backup on a drive protects the files.</summary>
public enum DestinationAdvice
{
    /// <summary>A removable disk: separate from the files, the recommended place.</summary>
    Good,

    /// <summary>Another disk in this PC: lost with the PC.</summary>
    Neutral,

    /// <summary>The disk Windows (and most likely the files) is on: lost with that disk.</summary>
    Risky,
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
        FreeText = strings.Format("Setup_Destination_Free", SizeText.Of(strings, volume.FreeBytes), SizeText.Of(strings, volume.TotalBytes));
        KindText = strings.Text(volume.IsRemovable ? "Setup_Destination_Removable" : "Setup_Destination_Fixed");
        Warning = volume.IsSystem ? strings.Text("Setup_Destination_SystemWarning") : string.Empty;
        AdviceKind = volume.IsSystem ? DestinationAdvice.Risky : volume.IsRemovable ? DestinationAdvice.Good : DestinationAdvice.Neutral;
        Advice = AdviceKind switch
        {
            DestinationAdvice.Risky => Warning,
            DestinationAdvice.Good => strings.Text("Setup_Destination_Advice_Removable"),
            _ => strings.Text("Setup_Destination_Advice_Fixed"),
        };
        UsedPercent = volume.TotalBytes > 0 ? Math.Round(100d * (volume.TotalBytes - volume.FreeBytes) / volume.TotalBytes, 1) : 0;
    }

    /// <summary>The disk is nearly full: more than this share of it is used.</summary>
    public const double NearlyFullPercent = 75;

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

    /// <summary>How well a backup here protects the files, in one sentence (the system drive's is its <see cref="Warning"/>).</summary>
    public string Advice { get; }

    public DestinationAdvice AdviceKind { get; }

    public bool IsGood => AdviceKind == DestinationAdvice.Good;

    public bool IsNeutral => AdviceKind == DestinationAdvice.Neutral;

    public bool IsRisky => AdviceKind == DestinationAdvice.Risky;

    /// <summary>How much of the drive is used, 0 to 100.</summary>
    public double UsedPercent { get; }

    /// <summary>Whether more than <see cref="NearlyFullPercent"/> of it is used.</summary>
    public bool IsNearlyFull => UsedPercent > NearlyFullPercent;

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

    /// <summary>Its size in bytes; <see langword="null"/> while it is being measured.</summary>
    public long? Bytes { get; internal set; }

    /// <summary>Its size in words; empty while it is being measured.</summary>
    [ObservableProperty]
    public partial string SizeText { get; internal set; } = string.Empty;

    /// <summary>Why the service refused it; empty when it did not.</summary>
    [ObservableProperty]
    public partial string Error { get; internal set; } = string.Empty;
}
