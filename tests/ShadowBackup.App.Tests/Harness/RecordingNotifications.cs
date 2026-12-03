using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>The notifications shell edge: records every toast shown, and lets a test click one.</summary>
internal sealed class RecordingNotifications : INotifications
{
    private readonly List<Toast> _shown = [];

    public event EventHandler<ToastActivatedEventArgs>? Activated;

    /// <summary>Every toast shown so far, oldest first.</summary>
    public IReadOnlyList<Toast> Shown
    {
        get
        {
            lock (_shown)
            {
                return [.. _shown];
            }
        }
    }

    public void Show(Toast toast)
    {
        lock (_shown)
        {
            _shown.Add(toast);
        }
    }

    /// <summary>The user clicks <paramref name="toast"/>: the app is activated with its argument, as Windows does.</summary>
    public void Click(Toast toast) => Activated?.Invoke(this, new ToastActivatedEventArgs(toast.Activation));

    /// <summary>The user clicks a toast's <paramref name="button"/>: the app is activated with the button's argument.</summary>
    public void Click(ToastButton button) => Activated?.Invoke(this, new ToastActivatedEventArgs(button.Activation));
}
