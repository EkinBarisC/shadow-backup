using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>Where one restored item is: waiting its turn, being written, or done.</summary>
public enum RestoreItemState
{
    Waiting,
    Running,
    Done,
}

/// <summary>
/// One item the user chose to restore (a file or a folder of the snapshot), its state while the restore runs, and
/// "Show in folder" for where it went.
/// </summary>
public sealed partial class RestoreItem : ObservableObject
{
    private readonly IStrings _strings;
    private readonly ILauncher _launcher;

    internal RestoreItem(string path, string target, IStrings strings, ILauncher launcher)
    {
        Path = path;
        FullPath = System.IO.Path.Combine(target, path);
        _strings = strings;
        _launcher = launcher;
    }

    /// <summary>The item's path in the snapshot, e.g. <c>Documents\sub</c>.</summary>
    public string Path { get; }

    /// <summary>Where the item is restored to.</summary>
    public string FullPath { get; }

    /// <summary>The item's own name.</summary>
    public string Name => System.IO.Path.GetFileName(Path);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    [NotifyPropertyChangedFor(nameof(IsDone))]
    [NotifyPropertyChangedFor(nameof(IsRunning))]
    [NotifyPropertyChangedFor(nameof(IsWaiting))]
    [NotifyCanExecuteChangedFor(nameof(ShowInFolderCommand))]
    public partial RestoreItemState State { get; internal set; }

    public bool IsDone => State == RestoreItemState.Done;

    public bool IsRunning => State == RestoreItemState.Running;

    public bool IsWaiting => State == RestoreItemState.Waiting;

    /// <summary>"Done", "Writing" or "Queued".</summary>
    public string StateText => _strings.Text(State switch
    {
        RestoreItemState.Running => "Restore_Item_Running",
        RestoreItemState.Done => "Restore_Item_Done",
        _ => "Restore_Item_Waiting",
    });

    /// <summary>Whether a progress path <paramref name="current"/> lies in this item.</summary>
    internal bool Holds(string current) =>
        string.Equals(current, Path, StringComparison.OrdinalIgnoreCase) ||
        current.StartsWith(Path + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Opens File Explorer at the restored item.</summary>
    [RelayCommand(CanExecute = nameof(IsDone))]
    private void ShowInFolder() => _launcher.ShowInFolder(FullPath);
}

/// <summary>A file the last restore did not write, why, and "Try again" for it alone with the same options.</summary>
public sealed partial class SkippedFile : ObservableObject
{
    private readonly Func<SkippedFile, Task> _tryAgain;

    internal SkippedFile(string path, string target, string reason, string repository, string snapshot, RestoreOptions options, Func<SkippedFile, Task> tryAgain)
    {
        Path = path;
        Target = target;
        FullPath = System.IO.Path.Combine(target, path);
        Reason = reason;
        Repository = repository;
        Snapshot = snapshot;
        Options = options;
        _tryAgain = tryAgain;
    }

    /// <summary>The file's path in the snapshot.</summary>
    public string Path { get; }

    /// <summary>Where it was to be written.</summary>
    public string FullPath { get; }

    /// <summary>Why it was not written, in the user's language.</summary>
    public string Reason { get; }

    internal string Target { get; }

    internal string Repository { get; }

    internal string Snapshot { get; }

    /// <summary>The options of the restore that skipped it, as they were when it started.</summary>
    internal RestoreOptions Options { get; }

    /// <summary>Whether it was not written because another program had it open (counted as in use, not skipped).</summary>
    internal bool InUse { get; init; }

    /// <summary>Restores this one file again, with the options of the restore that skipped it.</summary>
    [RelayCommand]
    private Task TryAgainAsync() => _tryAgain(this);
}
