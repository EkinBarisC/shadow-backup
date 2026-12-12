using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>The "open with the default app" shell edge: records every path opened instead of opening it.</summary>
internal sealed class RecordingLauncher : ILauncher
{
    private readonly List<string> _opened = [];
    private readonly List<string> _shown = [];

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

    /// <summary>Every path shown in File Explorer so far, oldest first.</summary>
    public IReadOnlyList<string> Shown
    {
        get
        {
            lock (_opened)
            {
                return [.. _shown];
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

    public void ShowInFolder(string path)
    {
        lock (_opened)
        {
            _shown.Add(path);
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
