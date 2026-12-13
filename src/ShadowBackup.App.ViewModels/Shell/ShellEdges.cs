namespace ShadowBackup.App.Shell;

/// <summary>The tray icon and its menu: what the tray shows about the user's protection, and what it offers.</summary>
public interface ITrayShell
{
    /// <summary>Shows <paramref name="state"/>: the icon, its tooltip, and the menu a click on the icon opens.</summary>
    void Show(TrayState state);
}

/// <summary>
/// What the tray icon shows: the app's icon with no badge (protected), dimmed (not known yet while connecting), or with
/// a badge for running, paused, needs attention or failed.
/// </summary>
public enum TrayStatus
{
    /// <summary>Every plan has a backup and nothing needs attention: no badge.</summary>
    Protected,

    /// <summary>A run is in progress.</summary>
    Running,

    /// <summary>The user paused all of their plans ("Pause all"), or every plan of theirs is paused.</summary>
    Paused,

    /// <summary>Something needs the user: no plan, a plan without any backup yet, a forgotten key, a nearly full disk.</summary>
    NeedsAttention,

    /// <summary>A plan's last backup failed, or the service is not reached.</summary>
    Failed,

    /// <summary>The app is reaching the service for the first time, so the status is not known yet: the icon dimmed.</summary>
    Connecting,
}

/// <summary>How the tray icon marks a <see cref="TrayStatus"/>: the plain icon, a badge in a status colour, or the icon dimmed.</summary>
public enum TrayBadge
{
    /// <summary>The plain app icon: protected.</summary>
    None,

    /// <summary>A badge in the accent colour: a run in progress.</summary>
    Running,

    /// <summary>A badge in the pending (neutral) colour: paused.</summary>
    Paused,

    /// <summary>A badge in the warning colour: something needs the user.</summary>
    NeedsAttention,

    /// <summary>A badge in the error colour: failed, or the service is not reached.</summary>
    Failed,

    /// <summary>
    /// The status is not known yet (connecting): the app icon dimmed to the pending colour with no badge, so it neither
    /// looks protected nor claims a problem.
    /// </summary>
    Unknown,
}

/// <summary>The tray icon's state and menu.</summary>
/// <param name="Status">The overall status the icon shows.</param>
/// <param name="RunInProgress">Whether a run is in progress (the icon shows it).</param>
/// <param name="ToolTip">The icon's tooltip.</param>
/// <param name="Menu">The menu, top to bottom.</param>
public sealed record TrayState(TrayStatus Status, bool RunInProgress, string ToolTip, IReadOnlyList<TrayMenuItem> Menu)
{
    /// <summary>How the icon marks <see cref="Status"/>.</summary>
    public TrayBadge Badge => Status switch
    {
        TrayStatus.Protected => TrayBadge.None,
        TrayStatus.Running => TrayBadge.Running,
        TrayStatus.Paused => TrayBadge.Paused,
        TrayStatus.NeedsAttention => TrayBadge.NeedsAttention,
        TrayStatus.Failed => TrayBadge.Failed,
        _ => TrayBadge.Unknown,
    };
}

/// <summary>One entry of the tray menu.</summary>
/// <param name="Text">Its text; empty for a separator.</param>
/// <param name="Invoke">What clicking it does; <see langword="null"/> for a label (shown disabled) or a separator.</param>
public sealed record TrayMenuItem(string Text, Func<Task>? Invoke)
{
    /// <summary>A line between groups of entries.</summary>
    public static TrayMenuItem Separator { get; } = new(string.Empty, null);

    public bool IsSeparator => Text.Length == 0;
}

/// <summary>
/// The registry entries that start the app (in the tray, <c>--tray</c>) when a user signs in to Windows. An installed app
/// is started by the MSI's machine-wide Run value, which each user turns off or on for themselves through their own
/// StartupApproved value (as Task Manager's Startup page does; no elevation). A development build has the user's own
/// Run value (M3's).
/// </summary>
public interface ISignInStore
{
    /// <summary>Whether this app runs from its installed location: the machine-wide Run value starts this exe.</summary>
    bool RunsInstalled { get; }

    /// <summary>The current user's own Run value starting this exe; setting it writes or removes it.</summary>
    bool UserRunEntry { get; set; }

    /// <summary>
    /// Whether the current user's StartupApproved value lets the machine-wide Run value start the app for them (yes
    /// when they never chose); setting it records their choice.
    /// </summary>
    bool MachineEntryApproved { get; set; }

    /// <summary>
    /// Whether the app starts in the tray when the current user signs in: installed, the machine-wide entry as this
    /// user approved it (<see cref="MachineEntryApproved"/>); a development build, the user's own Run value
    /// (<see cref="UserRunEntry"/>). Setting it changes that one.
    /// </summary>
    bool StartsAtSignIn
    {
        get => RunsInstalled ? MachineEntryApproved : UserRunEntry;
        set
        {
            if (RunsInstalled)
            {
                MachineEntryApproved = value;
            }
            else
            {
                UserRunEntry = value;
            }
        }
    }
}

/// <summary>What Settings &gt; About shows: the app's version, and its license and third-party notices files.</summary>
/// <param name="Version">The app's product version (the SemVer core).</param>
/// <param name="LicensePath">The license (MIT) beside the app.</param>
/// <param name="NoticesPath">The third-party notices beside the app; <see langword="null"/> when there are none (a development build).</param>
public sealed record AppAbout(string Version, string LicensePath, string? NoticesPath);

/// <summary>Asks the user to confirm an action, in a dialog owned by the app's window.</summary>
public interface IConfirmations
{
    /// <summary>Shows <paramref name="confirmation"/> and returns the button the user chose, and whether they ticked its acknowledgment.</summary>
    Task<ConfirmationResult> AskAsync(Confirmation confirmation);

    /// <summary>
    /// Whether the user confirmed: <paramref name="title"/> and <paramref name="text"/>, with a <paramref name="confirm"/>
    /// button and a <paramref name="cancel"/> button (the default).
    /// </summary>
    async Task<bool> ConfirmAsync(string title, string text, string confirm, string cancel) =>
        (await AskAsync(new Confirmation(title, text, confirm, cancel)).ConfigureAwait(true)).Confirmed;
}

/// <summary>
/// A confirmation dialog. The title says what will happen; each button names its action (the copy rule: no question).
/// </summary>
/// <param name="Title">What will happen.</param>
/// <param name="Text">The effect, in a sentence or two.</param>
/// <param name="Confirm">The primary button: the action.</param>
/// <param name="Cancel">The close button: leaves everything as it is.</param>
public sealed record Confirmation(string Title, string Text, string Confirm, string Cancel)
{
    /// <summary>A quieter paragraph under <see cref="Text"/>; <see langword="null"/> for none.</summary>
    public string? Note { get; init; }

    /// <summary>
    /// A check box the user must tick before <see cref="Confirm"/> is enabled ("I know this repository's password");
    /// <see langword="null"/> for none.
    /// </summary>
    public string? Acknowledgment { get; init; }

    /// <summary>A second action between <see cref="Confirm"/> and <see cref="Cancel"/> ("Update now"); <see langword="null"/> for none.</summary>
    public string? Alternative { get; init; }

    /// <summary>How far the work the dialog is about has come, 0 to 100, shown as a bar under the text; <see langword="null"/> for no bar.</summary>
    public double? Progress { get; init; }

    /// <summary>The button Enter presses: the safe one (<see cref="ConfirmationChoice.Cancel"/>) unless the dialog says otherwise.</summary>
    public ConfirmationChoice Default { get; init; } = ConfirmationChoice.Cancel;
}

/// <summary>The button the user chose in a <see cref="Confirmation"/>.</summary>
public enum ConfirmationChoice
{
    /// <summary>The close button, or the dialog was dismissed.</summary>
    Cancel,

    /// <summary>The primary button.</summary>
    Confirm,

    /// <summary>The second action button.</summary>
    Alternative,
}

/// <summary>What the user chose in a <see cref="Confirmation"/>.</summary>
/// <param name="Choice">The button.</param>
/// <param name="Acknowledged">Whether the acknowledgment was ticked (always <see langword="false"/> without one).</param>
public sealed record ConfirmationResult(ConfirmationChoice Choice, bool Acknowledged)
{
    public bool Confirmed => Choice == ConfirmationChoice.Confirm;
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

/// <summary>Opens a file with the app Windows associates with it, or shows it in File Explorer.</summary>
public interface ILauncher
{
    void OpenWithDefaultApp(string path);

    /// <summary>Opens File Explorer at the folder holding <paramref name="path"/>, with it selected.</summary>
    void ShowInFolder(string path);
}

/// <summary>
/// Starts the Windows Installer upgrade of "Update now": <c>msiexec /i &lt;MSI&gt; /l*v &lt;log&gt;</c>, elevated (one UAC
/// prompt, which a standard user's administrator can approve), with the MSI's normal UI. The app does not wait for it:
/// the MSI's Restart Manager closes the app and starts it again.
/// </summary>
public interface IInstallerLauncher
{
    /// <summary>
    /// Starts msiexec for <paramref name="msiPath"/>, logging verbosely to <paramref name="logPath"/>; <see langword="false"/>
    /// when the user cancelled the UAC prompt, so nothing started.
    /// </summary>
    bool StartElevated(string msiPath, string logPath);
}
