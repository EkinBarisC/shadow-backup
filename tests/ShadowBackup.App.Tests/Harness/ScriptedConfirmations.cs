using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>The confirmation dialog shell edge: answers with <see cref="Answer"/> and records what it asked.</summary>
internal sealed class ScriptedConfirmations : IConfirmations
{
    private readonly List<(string Title, string Text)> _asked = [];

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

    public Task<bool> ConfirmAsync(string title, string text, string confirm, string cancel)
    {
        lock (_asked)
        {
            _asked.Add((title, text));
        }

        return Task.FromResult(Answer);
    }
}
