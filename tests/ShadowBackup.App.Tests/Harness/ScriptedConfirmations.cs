using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>The confirmation dialog shell edge: answers with <see cref="Answer"/> and records what it asked.</summary>
internal sealed class ScriptedConfirmations : IConfirmations
{
    private readonly List<(string Title, string Text)> _asked = [];
    private readonly List<(string Confirm, string Cancel)> _buttons = [];

    /// <summary>Whether the user confirms; yes unless a test says otherwise.</summary>
    public bool Answer { get; set; } = true;

    /// <summary>Each dialog's title and text, oldest first.</summary>
    public IReadOnlyList<(string Title, string Text)> Asked
    {
        get
        {
            lock (_asked)
            {
                return [.. _asked];
            }
        }
    }

    /// <summary>Each dialog's confirm and cancel button texts, oldest first.</summary>
    public IReadOnlyList<(string Confirm, string Cancel)> Buttons
    {
        get
        {
            lock (_asked)
            {
                return [.. _buttons];
            }
        }
    }

    public Task<bool> ConfirmAsync(string title, string text, string confirm, string cancel)
    {
        lock (_asked)
        {
            _asked.Add((title, text));
            _buttons.Add((confirm, cancel));
        }

        return Task.FromResult(Answer);
    }
}
