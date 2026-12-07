using System.Collections.Concurrent;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>
/// The pickers shell edge: each folder or file pick answers with the next path a test queued (none cancels); "save as"
/// returns the path a test scripts and records every name it suggested.
/// </summary>
internal sealed class ScriptedPickers : IPickers
{
    /// <summary>The folders the user picks next, in order.</summary>
    public ConcurrentQueue<string> NextFolders { get; } = new();

    /// <summary>The files the user picks next, in order.</summary>
    public ConcurrentQueue<string> NextFiles { get; } = new();

    public Task<string?> PickFolderAsync() => Task.FromResult(NextFolders.TryDequeue(out var folder) ? folder : null);

    public Task<string?> PickFileAsync() => Task.FromResult(NextFiles.TryDequeue(out var file) ? file : null);

    private readonly List<string> _suggested = [];

    /// <summary>What the user picks next in "save as"; <see langword="null"/> cancels.</summary>
    public string? NextSaveFile { get; set; }

    /// <summary>The file name each "save as" started from, oldest first.</summary>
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
