using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>The file and folder pickers shell edge: returns what a test scripts and counts how often it was shown.</summary>
internal sealed class ScriptedPickers : IPickers
{
    private int _folderPicks;

    /// <summary>The folder the user picks next; <see langword="null"/> cancels.</summary>
    public string? NextFolder { get; set; }

    /// <summary>The file the user picks next; <see langword="null"/> cancels.</summary>
    public string? NextFile { get; set; }

    /// <summary>How many times the folder picker was shown.</summary>
    public int FolderPicks => Volatile.Read(ref _folderPicks);

    public Task<string?> PickFolderAsync()
    {
        Interlocked.Increment(ref _folderPicks);
        return Task.FromResult(NextFolder);
    }

    public Task<string?> PickFileAsync() => Task.FromResult(NextFile);
}

/// <summary>The "open with the default app" shell edge: records every path opened instead of opening it.</summary>
internal sealed class RecordingLauncher : ILauncher
{
    private readonly List<string> _opened = [];

    /// <summary>Every path opened so far, oldest first.</summary>
    public IReadOnlyList<string> Opened
    {
        get
        {
            lock (_opened)
            {
                return [.. _opened];
            }
        }
    }

    public void OpenWithDefaultApp(string path)
    {
        lock (_opened)
        {
            _opened.Add(path);
        }
    }
}

/// <summary>The system clock seen from a fixed time zone, so tests that group by local day do not depend on the PC's zone.</summary>
internal sealed class ZonedClock(TimeZoneInfo zone) : TimeProvider
{
    /// <summary>Istanbul: UTC+3 all year, so a time late in the UTC day falls on the next local day.</summary>
    public static ZonedClock Istanbul { get; } = new(TimeZoneInfo.FindSystemTimeZoneById("Turkey Standard Time"));

    public override TimeZoneInfo LocalTimeZone => zone;
}
