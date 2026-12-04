namespace ShadowBackup.App.Shell;

/// <summary>
/// Toasts (Windows App SDK <c>AppNotifications</c> in the app). Clicking a toast activates the app with the toast's
/// <see cref="Toast.Activation"/>, whether the app was running or not.
/// </summary>
public interface INotifications
{
    /// <summary>Raised, on the UI thread, when the user clicks a toast this app showed.</summary>
    event EventHandler<ToastActivatedEventArgs>? Activated;

    void Show(Toast toast);
}

/// <summary>A toast: two lines of text, and what the app does when it is clicked.</summary>
/// <param name="Title">The first line.</param>
/// <param name="Body">The second line.</param>
/// <param name="Activation">The argument the app is activated with on a click (see <c>AppActivation</c>).</param>
public sealed record Toast(string Title, string Body, string Activation)
{
    /// <summary>The toast's buttons, in order; none by default.</summary>
    public IReadOnlyList<ToastButton> Buttons { get; init; } = [];
}

/// <summary>A button on a toast.</summary>
/// <param name="Text">Its label.</param>
/// <param name="Activation">The argument the app is activated with when it is clicked (see <c>AppActivation</c>).</param>
public sealed record ToastButton(string Text, string Activation);

public sealed class ToastActivatedEventArgs(string activation) : EventArgs
{
    /// <summary>The clicked toast's <see cref="Toast.Activation"/>.</summary>
    public string Activation { get; } = activation;
}
