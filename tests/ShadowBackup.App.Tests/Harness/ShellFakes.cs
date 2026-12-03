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
