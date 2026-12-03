namespace ShadowBackup.App.Shell;

/// <summary>
/// Whether this app instance runs elevated, and starting an elevated one. The app never asks for elevation for normal
/// use; a standard user who needs an administrator-only action restarts it elevated. An elevated instance runs
/// window-only: no tray, no toasts (an elevated process cannot show them), no idle reports.
/// </summary>
public interface IElevation
{
    /// <summary>Whether this instance runs elevated (window-only).</summary>
    bool IsElevated { get; }

    /// <summary>
    /// Starts an elevated, window-only instance (Windows asks the user to consent) and closes this window; returns
    /// <see langword="false"/> when the user declined, and this instance goes on.
    /// </summary>
    bool RestartElevated();
}

/// <summary>Prints text, such as a recovery key, through the system's print dialog.</summary>
public interface IPrinter
{
    /// <summary>Prints <paramref name="text"/> as a document named <paramref name="title"/>; <see langword="false"/> when the user cancelled.</summary>
    Task<bool> PrintAsync(string title, string text);
}
