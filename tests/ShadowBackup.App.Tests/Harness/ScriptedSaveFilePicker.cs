using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>The "save as" picker shell edge: returns the path a test scripts and records every name it suggested.</summary>
internal sealed class ScriptedSaveFilePicker : ISaveFilePicker
{
    private readonly List<string> _suggested = [];

    /// <summary>What the user picks next; <see langword="null"/> cancels.</summary>
    public string? NextSaveFile { get; set; }

    /// <summary>The file name each pick started from, oldest first.</summary>
    public IReadOnlyList<string> SuggestedSaveFileNames
    {
        get
        {
            lock (_suggested)
            {
                return [.. _suggested];
            }
        }
    }

    public Task<string?> PickSaveFileAsync(string suggestedFileName)
    {
        lock (_suggested)
        {
            _suggested.Add(suggestedFileName);
        }

        return Task.FromResult(NextSaveFile);
    }
}
