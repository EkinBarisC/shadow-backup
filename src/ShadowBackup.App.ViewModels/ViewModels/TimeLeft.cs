using ShadowBackup.App.Shell;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// About how long a run has left, the one rule every run's progress shares: the bytes still to go at the rate of the
/// last <see cref="Window"/> (up to now, so a stall slows it), not the average since the start, so a slow start does
/// not skew it. One per run: feed it each progress the run reports.
/// </summary>
public sealed class TimeLeft(TimeProvider time)
{
    /// <summary>How far back the rate looks.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    /// <summary>How long the run is watched before there is an estimate.</summary>
    public static readonly TimeSpan Settling = TimeSpan.FromSeconds(5);

    private readonly List<(long At, long Done)> _samples = [];
    private long _total;

    /// <summary>The run has done <paramref name="done"/> bytes of <paramref name="total"/> (0 when not known yet) by now.</summary>
    public void Add(long done, long total)
    {
        _samples.Add((time.GetTimestamp(), done));
        _total = total;
    }

    /// <summary>
    /// About how long is left at the recent rate; <see langword="null"/> before <see cref="Settling"/> has passed, without
    /// a total, or while nothing moves.
    /// </summary>
    public TimeSpan? Estimate()
    {
        if (_samples.Count == 0 || _total <= 0)
        {
            return null;
        }

        var now = time.GetTimestamp();
        if (time.GetElapsedTime(_samples[0].At, now) < Settling)
        {
            return null;
        }

        // The rate runs from the newest sample at least a window old (the oldest when none is) to now.
        var start = _samples.FindLastIndex(s => time.GetElapsedTime(s.At, now) >= Window);
        if (start > 0)
        {
            _samples.RemoveRange(0, start);
        }

        var from = _samples[0];
        var latest = _samples[^1];
        var rate = (latest.Done - from.Done) / time.GetElapsedTime(from.At, now).TotalSeconds;
        return rate > 0 ? TimeSpan.FromSeconds(Math.Max(0, _total - latest.Done) / rate) : null;
    }
}

/// <summary>An estimate of the time left in words: "about 12 minutes left", "about a minute left", "less than a minute left".</summary>
public static class TimeLeftText
{
    /// <summary><paramref name="left"/> in words; empty when there is no estimate.</summary>
    public static string Of(IStrings strings, TimeSpan? left)
    {
        ArgumentNullException.ThrowIfNull(strings);
        if (left is not { } value)
        {
            return string.Empty;
        }

        var minutes = (long)Math.Round(value.TotalMinutes, MidpointRounding.AwayFromZero);
        return value < TimeSpan.FromMinutes(1) ? strings.Text("TimeLeft_UnderMinute")
            : minutes <= 1 ? strings.Text("TimeLeft_OneMinute")
            : strings.Format("TimeLeft_Minutes", minutes);
    }
}
