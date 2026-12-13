using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Service.Tests;

namespace ShadowBackup.App.Tests;

/// <summary>
/// The time-left rule every run's progress shares: worked out from recent throughput, so a slow start does not skew it,
/// and no estimate until there is enough to go on.
/// </summary>
public sealed class TimeLeftTests
{
    private const long MB = 1024 * 1024;

    private static readonly DateTimeOffset June1 = new(2026, 6, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly FakeClock _clock = new(June1, TimeZoneInfo.Utc);

    [Fact]
    public void Steady_throughput_gives_the_bytes_left_at_that_rate()
    {
        var left = new TimeLeft(_clock);
        left.Add(0, 100 * MB);
        _clock.Advance(TimeSpan.FromSeconds(10));
        left.Add(10 * MB, 100 * MB);

        // 1 MB/s with 90 MB to go.
        Assert.Equal(TimeSpan.FromSeconds(90), left.Estimate());
    }

    [Fact]
    public void There_is_no_estimate_until_some_time_has_passed_or_while_nothing_moves()
    {
        var left = new TimeLeft(_clock);
        Assert.Null(left.Estimate());

        left.Add(0, 100 * MB);
        left.Add(10 * MB, 100 * MB);
        Assert.Null(left.Estimate());

        _clock.Advance(TimeSpan.FromSeconds(2));
        left.Add(12 * MB, 100 * MB);
        Assert.Null(left.Estimate());

        var stalled = new TimeLeft(_clock);
        stalled.Add(5 * MB, 100 * MB);
        _clock.Advance(TimeSpan.FromSeconds(20));
        stalled.Add(5 * MB, 100 * MB);
        Assert.Null(stalled.Estimate());
    }

    [Fact]
    public void There_is_no_estimate_without_a_total()
    {
        var left = new TimeLeft(_clock);
        left.Add(0, 0);
        _clock.Advance(TimeSpan.FromSeconds(10));
        left.Add(10 * MB, 0);

        Assert.Null(left.Estimate());
    }

    [Fact]
    public void A_slow_start_does_not_skew_the_estimate_once_the_run_speeds_up()
    {
        var left = new TimeLeft(_clock);
        left.Add(0, 200 * MB);

        // Ten minutes at 10 KB/s...
        for (var i = 0; i < 60; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(10));
            left.Add((i + 1) * 100 * 1024, 200 * MB);
        }

        // ...then a minute at 1 MB/s: the estimate follows the new rate, not the average since the start.
        var done = 60 * 100 * 1024L;
        for (var i = 0; i < 6; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(10));
            done += 10 * MB;
            left.Add(done, 200 * MB);
        }

        var estimate = left.Estimate();
        Assert.NotNull(estimate);
        Assert.InRange(estimate.Value.TotalSeconds, (200 * MB - done) / (double)MB * 0.95, (200 * MB - done) / (double)MB * 1.05);
    }

    [Fact]
    public void A_stall_lowers_the_rate_as_time_passes()
    {
        var left = new TimeLeft(_clock);
        left.Add(0, 100 * MB);
        _clock.Advance(TimeSpan.FromSeconds(10));
        left.Add(10 * MB, 100 * MB);
        var before = left.Estimate();

        _clock.Advance(TimeSpan.FromSeconds(10));

        Assert.True(left.Estimate() > before);
    }

    [Theory]
    [InlineData(-1, "")]
    [InlineData(0, "less than a minute left")]
    [InlineData(20, "less than a minute left")]
    [InlineData(70, "about a minute left")]
    [InlineData(100, "about 2 minutes left")]
    [InlineData(25 * 60, "about 25 minutes left")]
    public void The_estimate_reads_as_about_how_many_minutes_are_left(int seconds, string expected)
    {
        TimeSpan? estimate = seconds < 0 ? null : TimeSpan.FromSeconds(seconds);

        Assert.Equal(expected, TimeLeftText.Of(new TestLanguage(), estimate));
    }
}
