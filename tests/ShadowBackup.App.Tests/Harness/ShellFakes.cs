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

/// <summary>The printer shell edge: keeps what was printed instead of printing it.</summary>
internal sealed class RecordingPrinter : IPrinter
{
    private readonly List<(string Title, string Text)> _printed = [];

    /// <summary>Every document printed so far, oldest first.</summary>
    public IReadOnlyList<(string Title, string Text)> Printed
    {
        get
        {
            lock (_printed)
            {
                return [.. _printed];
            }
        }
    }

    public Task<bool> PrintAsync(string title, string text)
    {
        lock (_printed)
        {
            _printed.Add((title, text));
        }

        return Task.FromResult(true);
    }
}

/// <summary>The elevation shell edge: a non-elevated instance that counts the restarts asked for instead of restarting.</summary>
internal sealed class RecordingElevation : IElevation
{
    private int _restarts;

    public bool IsElevated => false;

    /// <summary>How many times "Restart as administrator" was asked for.</summary>
    public int Restarts => Volatile.Read(ref _restarts);

    public bool RestartElevated()
    {
        Interlocked.Increment(ref _restarts);
        return true;
    }
}
