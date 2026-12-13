using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>The confirmation dialog shell edge: answers with <see cref="Choice"/> and records what it asked.</summary>
internal sealed class ScriptedConfirmations : IConfirmations
{
    private readonly List<Confirmation> _requests = [];

    /// <summary>The button the user presses; the primary one unless a test says otherwise.</summary>
    public ConfirmationChoice Choice { get; set; } = ConfirmationChoice.Confirm;

    /// <summary>Whether the user ticks a dialog's acknowledgment; yes unless a test says otherwise.</summary>
    public bool Acknowledges { get; set; } = true;

    /// <summary>Each dialog, oldest first.</summary>
    public IReadOnlyList<Confirmation> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public Task<ConfirmationResult> AskAsync(Confirmation confirmation)
    {
        lock (_requests)
        {
            _requests.Add(confirmation);
        }

        return Task.FromResult(new ConfirmationResult(Choice, confirmation.Acknowledgment is not null && Acknowledges));
    }
}
