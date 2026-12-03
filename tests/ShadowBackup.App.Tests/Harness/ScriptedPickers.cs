using System.Collections.Concurrent;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>The folder and file pickers shell edge: each pick answers with the next path a test queued; none cancels.</summary>
internal sealed class ScriptedPickers : IPickers
{
    /// <summary>The folders the user picks next, in order.</summary>
    public ConcurrentQueue<string> NextFolders { get; } = new();

    /// <summary>The files the user picks next, in order.</summary>
    public ConcurrentQueue<string> NextFiles { get; } = new();

    public Task<string?> PickFolderAsync() => Task.FromResult(NextFolders.TryDequeue(out var folder) ? folder : null);

    public Task<string?> PickFileAsync() => Task.FromResult(NextFiles.TryDequeue(out var file) ? file : null);
}
