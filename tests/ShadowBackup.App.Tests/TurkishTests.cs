using System.Text.RegularExpressions;

using ShadowBackup.App.Shell;
using ShadowBackup.App.Tests.Harness;
using ShadowBackup.Service.State;

using static ShadowBackup.App.Tests.Harness.RunHistory;

namespace ShadowBackup.App.Tests;

/// <summary>The app in Turkish: its resources, and the Turkish culture's formatting and sorting (the dotted and dotless i).</summary>
public sealed partial class TurkishTests
{
    private const string Password = "correct horse battery staple";

    [Fact]
    public async Task Activity_shows_runs_in_Turkish_with_Turkish_numbers_sizes_durations_and_dates()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var backup = Run(Monday, plan: (Guid.NewGuid(), "Belgeler"), duration: TimeSpan.FromSeconds(95));
        backup.Files = 1234;
        backup.BytesRead = 5 * 1024 * 1024 + 512 * 1024;
        backup.BytesAdded = 1024;
        await PlantAsync(service,
            backup,
            Run(Monday.AddHours(1), status: RunStatusValue.Interrupted, trigger: "catch-up", error: "The service stopped."));
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);

        await app.OnUi(() => app.Activity.RefreshAsync());
        var rows = await app.OnUi(() => app.Activity.Runs.ToList());

        Assert.Equal(["Yedekleme", "Yedekleme"], rows.Select(r => r.Kind));
        Assert.Equal(["Yarıda kesildi", "Başarılı"], rows.Select(r => r.Outcome));
        Assert.Equal(["Telafi", "Elle"], rows.Select(r => r.Trigger));
        Assert.Equal(["Plan yok", "Belgeler"], rows.Select(r => r.Plan));
        Assert.Equal("1 dk 35 sn", rows[1].Duration);
        Assert.Equal("1.234 dosya, 5,5 MB okundu, 1,0 KB eklendi", rows[1].Summary);

        // Day.month.year and a 24-hour clock, in whatever time zone the machine is in.
        Assert.Matches(TurkishDateTime(), rows[1].StartedAt);
        Assert.Equal("Tüm türler", await app.OnUi(() => app.Activity.KindChoices[0].Title));
    }

    [Fact]
    public async Task Plans_sort_by_the_Turkish_alphabet()
    {
        using var temp = new TempDirectory();
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        var source = Directory.CreateDirectory(temp.Combine("Documents")).FullName;

        // In Turkish, Ç is a letter of its own after C, and the dotless ı comes before i.
        foreach (var name in new[] { "ikinci", "Dolap", "Çiçek", "ılık", "Czar" })
        {
            Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "create", name, source, "--repo", "laptop")).ExitCode);
        }

        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        await app.OnUi(() => app.Plans.RefreshAsync());

        Assert.Equal(["Czar", "Çiçek", "Dolap", "ılık", "ikinci"], await app.OnUi(() => app.Plans.Plans.Select(p => p.Name).ToList()));
    }

    [GeneratedRegex(@"^\d{2}\.\d{2}\.\d{4} \d{2}:\d{2}$")]
    private static partial Regex TurkishDateTime();
}
