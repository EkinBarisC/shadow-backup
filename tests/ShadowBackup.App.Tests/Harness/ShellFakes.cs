using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>The clipboard shell edge: keeps what was copied.</summary>
internal sealed class RecordingClipboard : IClipboard
{
    private string? _text;

    /// <summary>The text last copied; <see langword="null"/> before anything was.</summary>
    public string? Text => Volatile.Read(ref _text);

    public void SetText(string text) => Volatile.Write(ref _text, text);
}

/// <summary>The pickers shell edge: answers with whatever the test set, as if the user picked it.</summary>
internal sealed class ScriptedPickers : IPickers
{
    /// <summary>What the next folder or file picker returns; <see langword="null"/> is a cancelled picker.</summary>
    public string? Folder { get; set; }

    public string? File { get; set; }

    /// <summary>Where the save picker saves; <see langword="null"/> is a cancelled picker.</summary>
    public string? SaveFile { get; set; }

    /// <summary>The file name the last save picker suggested.</summary>
    public string? SuggestedFileName { get; private set; }

    public Task<string?> PickFolderAsync() => Task.FromResult(Folder);

    public Task<string?> PickFileAsync() => Task.FromResult(File);

    public Task<string?> PickSaveFileAsync(string suggestedFileName)
    {
        SuggestedFileName = suggestedFileName;
        return Task.FromResult(SaveFile);
    }
}
