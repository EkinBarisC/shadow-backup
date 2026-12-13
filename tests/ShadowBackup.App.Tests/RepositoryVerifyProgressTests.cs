using System.Text.RegularExpressions;

using ShadowBackup.App.Shell;
using ShadowBackup.App.Tests.Harness;

namespace ShadowBackup.App.Tests;

/// <summary>
/// A verify in progress on its repository's card, whoever started it: the percent and bar, the bytes read out of the
/// total, about how long is left, and "No damage so far" or the problems found, in English and in Turkish.
/// </summary>
public sealed partial class RepositoryVerifyProgressTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Attaching_to_a_data_verify_part_way_shows_its_percent_bytes_read_and_no_damage_so_far()
    {
        await using var held = await HeldVerify.StartAsync(_temp);
        var (app, item) = (held.App, held.Item);

        var card = await app.OnUi(() => (item.VerifyProgressText, item.VerifyProgressValue, item.VerifyBytesText, item.VerifyProblemsText, item.VerifyTimeLeftText));

        Assert.Matches(EnglishPercent(), card.VerifyProgressText);
        var percent = int.Parse(EnglishPercent().Match(card.VerifyProgressText).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(card.VerifyProgressValue, Math.Max(percent, 0.001), percent + 1);
        Assert.True(card.VerifyProgressValue < 100, $"progress {card.VerifyProgressValue}");
        Assert.Matches(EnglishBytes(), card.VerifyBytesText);
        Assert.Equal("No damage so far", card.VerifyProblemsText);
        Assert.Equal(string.Empty, card.VerifyTimeLeftText);
    }

    [Fact]
    public async Task A_verify_reading_a_sample_of_the_data_does_not_say_it_reads_all_of_it()
    {
        await using var held = await HeldVerify.StartAsync(_temp, subset: 0.99);

        Assert.Matches(EnglishSamplePercent(), await held.App.OnUi(() => held.Item.VerifyProgressText));
    }

    [Fact]
    public async Task A_verify_reading_a_sample_of_the_data_reads_in_Turkish()
    {
        await using var held = await HeldVerify.StartAsync(_temp, AppLanguage.Turkish, subset: 0.99);

        Assert.Matches(TurkishSamplePercent(), await held.App.OnUi(() => held.Item.VerifyProgressText));
    }

    [Fact]
    public async Task A_verify_that_moves_says_about_how_long_is_left()
    {
        await using var held = await HeldVerify.StartAsync(_temp);
        var (app, item) = (held.App, held.Item);
        var before = await app.OnUi(() => item.VerifyBytesText);

        held.Clock.Advance(TimeSpan.FromSeconds(20));
        held.Step();
        await app.UntilAsync(() => item.VerifyBytesText != before, "the card shows the next pack read");

        Assert.EndsWith(" left", await app.OnUi(() => item.VerifyTimeLeftText), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_verify_that_found_a_problem_says_how_many()
    {
        await using var held = await HeldVerify.StartAsync(_temp, stray: true);

        Assert.Equal("1 problem found", await held.App.OnUi(() => held.Item.VerifyProblemsText));
    }

    [Fact]
    public async Task A_verify_in_progress_reads_in_Turkish()
    {
        await using var held = await HeldVerify.StartAsync(_temp, AppLanguage.Turkish, stray: true);
        var (app, item) = (held.App, held.Item);

        var card = await app.OnUi(() => (item.VerifyProgressText, item.VerifyBytesText, item.VerifyProblemsText));

        Assert.Matches(TurkishPercent(), card.VerifyProgressText);
        Assert.Matches(TurkishBytes(), card.VerifyBytesText);
        Assert.Equal("1 sorun bulundu", card.VerifyProblemsText);
    }

    [Fact]
    public async Task No_damage_so_far_reads_in_Turkish()
    {
        await using var held = await HeldVerify.StartAsync(_temp, AppLanguage.Turkish);

        Assert.Equal("Şu ana kadar hasar yok", await held.App.OnUi(() => held.Item.VerifyProblemsText));
    }

    [GeneratedRegex(@"^Reading all data · (\d+)%$")]
    private static partial Regex EnglishPercent();

    [GeneratedRegex(@"^Reading data · (\d+)%$")]
    private static partial Regex EnglishSamplePercent();

    [GeneratedRegex(@"^Veriler okunuyor · %\d+$")]
    private static partial Regex TurkishSamplePercent();

    [GeneratedRegex(@"^[\d.,]+ (bytes|KB) of [\d.,]+ KB$")]
    private static partial Regex EnglishBytes();

    [GeneratedRegex(@"^Tüm veriler okunuyor · %\d+$")]
    private static partial Regex TurkishPercent();

    [GeneratedRegex(@"^[\d.,]+ (bayt|KB) / [\d.,]+ KB$")]
    private static partial Regex TurkishBytes();
}
