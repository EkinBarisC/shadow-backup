using System.Text.RegularExpressions;

using ShadowBackup.App.Shell;
using ShadowBackup.App.Tests.Harness;
using ShadowBackup.Contracts;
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
    public async Task Home_says_in_Turkish_that_a_plan_without_a_schedule_has_no_backup_yet()
    {
        using var temp = new TempDirectory();
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        var source = Directory.CreateDirectory(temp.Combine("Belgeler")).FullName;
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "create", "Belgeler", source, "--repo", "laptop")).ExitCode);
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);

        await app.UntilAsync(() => app.Home.Plans.Count == 1, "Home shows the plan");
        var hero = await app.OnUi(() => (app.Home.IsFirstRun, app.Home.StatusText, app.Home.LastSuccessAgo, app.Home.HeroDetail, app.Home.Plans[0].StateText));

        Assert.Equal(
            (true, "Henüz yedek yok", "Henüz yok", "Belgeler planının zamanlanmış çalıştırması yok. İlk yedeği Şimdi yedekle ile alın.", "Bekliyor"),
            hero);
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

    [Fact]
    public async Task Run_details_show_known_service_codes_in_Turkish_and_anything_else_in_the_services_English()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var run = Run(Monday, status: RunStatusValue.Failed);
        run.SetError("Unexpected error: The disk is full.", ServiceMessageCodes.UnexpectedError, "The disk is full.");
        var skipped = Run(Monday.AddHours(1), status: RunStatusValue.Skipped, trigger: "schedule");
        skipped.SetError(
            "The PC is running on battery and the plan runs only on AC power. It runs when the PC is plugged in.", ServiceMessageCodes.PlanOnBattery);
        await PlantAsync(service, run, skipped);
        await PlantWarningsAsync(service, run,
            (@"C:\Data\a.txt", "Not restored: a file with this name is in the way.", ServiceMessageCodes.FileInTheWay, []),
            (@"C:\Data\b.txt", "Cannot read file: Access is denied.", ServiceMessageCodes.CannotReadFile, ["Access is denied."]),
            (@"C:\Data\c.txt", "Skipped: a newer service's reason.", "SomethingANewerServiceSays", ["x"]),
            (@"C:\Data\d.txt", "Recorded before warnings had codes.", null, []));
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);

        await app.OnUi(() => app.Activity.RefreshAsync());
        var explanation = await app.OnUi(() => app.Activity.Runs[0].Explanation);
        await app.OnUi(() => app.Activity.OpenRunAsync(run.Id.ToString()));
        var details = await app.OnUi(() => app.Activity.Details!);

        Assert.Equal(
            "Bir koşul bu zamanlanmış çalıştırmayı erteledi: Bilgisayar pil gücüyle çalışıyor ve plan yalnızca şebeke gücünde çalışır. "
            + "Bilgisayar prize takılınca çalışacak. Koşul ortadan kalkınca plan çalışır.",
            explanation);
        Assert.Equal("Beklenmeyen hata: The disk is full.", await app.OnUi(() => details.Error));
        Assert.Equal(
            [
                "Geri yüklenmedi: aynı adda bir dosya zaten var.",
                "Dosya okunamadı: Access is denied.",
                "Skipped: a newer service's reason.",
                "Recorded before warnings had codes.",
            ],
            await app.OnUi(() => details.Warnings.Select(w => w.Message).ToList()));
    }

    [Fact]
    public async Task A_run_that_waited_for_idle_as_long_as_its_plan_allows_says_so_in_Turkish()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var run = Run(Monday, trigger: "schedule");
        run.TriggerDetails = "Started without waiting longer for the owner to be idle: it waited 1 h 30 min, the longest the plan allows.";
        run.TriggerDetailsCode = ServiceMessageCodes.WaitedForIdleLongest;
        run.TriggerDetailsArgs = ["90"];
        await PlantAsync(service, run);
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);

        await app.OnUi(() => app.Activity.RefreshAsync());

        Assert.Equal(
            "Bilgisayarı kullanmadığınız zaman daha fazla beklenmeden başladı: planın izin verdiği en uzun süre olan 90 dakika bekledi.",
            await app.OnUi(() => app.Activity.Runs[0].Explanation));
    }

    [Fact]
    public async Task A_refusal_with_a_known_code_shows_in_Turkish_on_the_field_it_is_about()
    {
        using var temp = new TempDirectory();
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        var missing = temp.Combine("Nowhere");
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        await app.UntilStateAsync(ServiceConnectionState.Connected);

        await app.OnUi(() => app.Plans.NewPlanAsync());
        var editor = await app.OnUi(() => app.Plans.Editor!);
        await app.OnUi(() =>
        {
            editor.Name = "Belgeler";
            editor.AddSource(missing);
        });
        await app.OnUi(() => app.Plans.SaveEditorAsync());

        Assert.Equal($"'{missing}' konumunda bir klasör ya da dosya yok.", await app.OnUi(() => editor.Sources[0].Error));
    }

    [GeneratedRegex(@"^\d{2}\.\d{2}\.\d{4} \d{2}:\d{2}$")]
    private static partial Regex TurkishDateTime();
}
