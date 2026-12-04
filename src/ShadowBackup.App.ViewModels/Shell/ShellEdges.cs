namespace ShadowBackup.App.Shell;

/// <summary>The tray icon and its menu: what the tray shows about the user's protection, and what it offers.</summary>
public interface ITrayShell
{
    /// <summary>Shows <paramref name="state"/>: the icon, its tooltip, and the menu a click on the icon opens.</summary>
    void Show(TrayState state);
}

/// <summary>What the tray icon shows.</summary>
public enum TrayStatus
{
    /// <summary>Every plan has a backup and nothing needs attention.</summary>
    Protected,

    /// <summary>Something needs the user (a failed run, a forgotten key).</summary>
    NeedsAttention,

    /// <summary>No plan, or a plan without any backup yet.</summary>
    NotProtected,

    /// <summary>The service is not reached, so the status is unknown.</summary>
    Disconnected,
}

/// <summary>The tray icon's state and menu.</summary>
/// <param name="Status">The overall status the icon shows.</param>
/// <param name="RunInProgress">Whether a run is in progress (the icon shows it).</param>
/// <param name="ToolTip">The icon's tooltip.</param>
/// <param name="Menu">The menu, top to bottom.</param>
public sealed record TrayState(TrayStatus Status, bool RunInProgress, string ToolTip, IReadOnlyList<TrayMenuItem> Menu);

/// <summary>One entry of the tray menu.</summary>
/// <param name="Text">Its text; empty for a separator.</param>
/// <param name="Invoke">What clicking it does; <see langword="null"/> for a label (shown disabled) or a separator.</param>
public sealed record TrayMenuItem(string Text, Func<Task>? Invoke)
{
    /// <summary>A line between groups of entries.</summary>
    public static TrayMenuItem Separator { get; } = new(string.Empty, null);

    public bool IsSeparator => Text.Length == 0;
}

/// <summary>Whether the app starts (in the tray) when the user signs in to Windows: a per-user Run entry with <c>--tray</c>.</summary>
public interface IStartAtSignIn
{
    bool IsEnabled { get; set; }
}

/// <summary>Asks the user to confirm an action, in a dialog owned by the app's window.</summary>
public interface IConfirmations
{
    /// <summary>
    /// Whether the user confirmed: <paramref name="title"/> and <paramref name="text"/>, with a <paramref name="confirm"/>
    /// button and a <paramref name="cancel"/> button (the default).
    /// </summary>
    Task<bool> ConfirmAsync(string title, string text, string confirm, string cancel);
}

/// <summary>File and folder pickers, owned by the app's window.</summary>
public interface IPickers
{
    /// <summary>A folder the user picks; <see langword="null"/> when they cancel.</summary>
    Task<string?> PickFolderAsync();

    /// <summary>A file the user picks; <see langword="null"/> when they cancel.</summary>
    Task<string?> PickFileAsync();

    /// <summary>Where the user chooses to save a file, starting from <paramref name="suggestedFileName"/>; <see langword="null"/> when they cancel.</summary>
    Task<string?> PickSaveFileAsync(string suggestedFileName);
}

/// <summary>The clipboard.</summary>
public interface IClipboard
{
    void SetText(string text);
}

/// <summary>Opens a file with the app Windows associates with it.</summary>
public interface ILauncher
{
    void OpenWithDefaultApp(string path);
}
