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

/// <summary>
/// The installer shell edge: records each elevated msiexec the app asked for instead of starting it; the user approves
/// the UAC prompt unless <see cref="DeclineUac"/>.
/// </summary>
internal sealed class RecordingInstallerLauncher : IInstallerLauncher
{
    private readonly List<(string Msi, string Log)> _asked = [];

    /// <summary>Whether the user cancels the UAC prompt (so msiexec never starts).</summary>
    public bool DeclineUac { get; set; }

    /// <summary>Every msiexec asked for (approved or not), oldest first: the MSI and the log path.</summary>
    public IReadOnlyList<(string Msi, string Log)> Asked
    {
        get
        {
            lock (_asked)
            {
                return [.. _asked];
            }
        }
    }

    public bool StartElevated(string msiPath, string logPath)
    {
        lock (_asked)
        {
            _asked.Add((msiPath, logPath));
        }

        return !DeclineUac;
    }
}
