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
    public async Task A_running_backup_on_Home_says_in_Turkish_what_it_has_written_to_the_repository()
    {
        using var temp = new TempDirectory();
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        var source = Directory.CreateDirectory(temp.Combine("Belgeler")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "create", "Belgeler", source, "--repo", "laptop")).ExitCode);
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        await app.UntilAsync(() => app.Home.Plans.Count == 1, "Home shows the plan");

        await app.OnUi(() => app.Home.Plans[0].BackUpNowCommand.Execute(null));
        await gate.Reached;
        await app.UntilAsync(() => app.Home.Runs.Count == 1 && app.Home.Runs[0].HasWritten, "the run shows what it has written");
        var run = await app.OnUi(() => app.Home.Runs[0]);
        var written = await app.OnUi(() => run.WrittenText);
        await app.OnUi(() => run.CancelCommand.Execute(null));
        await app.UntilAsync(() => app.Home.Runs.Count == 0, "the stopped run leaves Home");
        gate.Release();

        Assert.Equal("Depoya yazılan", new ReswStrings(AppLanguage.Turkish).Text("HomeRunMetricWritten.Text"));
        Assert.Equal("0 bayt", written);
    }

    [Fact]
    public async Task A_running_backup_on_Home_says_in_Turkish_that_it_is_scanning_until_its_sources_are_counted()
    {
        using var temp = new TempDirectory();
        var gate = GatedFileSystem.HoldingClassifyOf("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        var source = Directory.CreateDirectory(temp.Combine("Belgeler")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "create", "Belgeler", source, "--repo", "laptop")).ExitCode);
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        await app.UntilAsync(() => app.Home.Plans.Count == 1, "Home shows the plan");

        await app.OnUi(() => app.Home.Plans[0].BackUpNowCommand.Execute(null));
        await gate.Reached;
        await app.UntilAsync(() => app.Home.Runs.Count == 1 && app.Home.Runs[0].ScannedFiles == 1, "the run shows what it scanned");
        var scanning = await app.OnUi(() => app.Home.Runs[0].PercentText);
        gate.Release();
        await app.UntilAsync(() => app.Home.Runs.Count == 0, "the run ends");

        Assert.Equal("Taranıyor…", scanning);
    }

    [Fact]
    public async Task A_running_backup_on_Home_says_in_Turkish_its_percent_and_about_how_long_is_left()
    {
        using var temp = new TempDirectory();
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        var source = Directory.CreateDirectory(temp.Combine("Belgeler")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "alfa");
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "create", "Belgeler", source, "--repo", "laptop")).ExitCode);
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish, liveClock: clock);
        await app.UntilAsync(() => app.Home.Plans.Count == 1, "Home shows the plan");

        await app.OnUi(() => app.Home.Plans[0].BackUpNowCommand.Execute(null));
        await gate.Reached;
        await app.UntilAsync(() => app.Home.Runs.Count == 1 && app.Home.Runs[0].HasPercent && app.Home.Runs[0].ScannedFiles == 1, "the run shows its percent");
        var run = await app.OnUi(() => app.Home.Runs[0]);
        var counted = await app.OnUi(() => run.PercentText);

        // 600 more bytes a minute on: 10 bytes a second, with 6,000 to go.
        clock.Advance(TimeSpan.FromMinutes(1));
        await app.OnUi(() => app.Session.Live.Apply(HomeTests.BackupProgressOf(run.Id, done: 604, total: 6604)));
        var later = await app.OnUi(() => (run.PercentText, run.TimeLeftText));
        await app.OnUi(() => run.CancelCommand.Execute(null));
        gate.Release();
        await app.UntilAsync(() => app.Home.Runs.Count == 0, "the stopped run leaves Home");

        Assert.Equal("%50", counted);
        Assert.Equal(("%9", "yaklaşık 10 dakika kaldı"), later);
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

    [Fact]
    public async Task The_restore_result_and_its_skipped_file_read_in_Turkish()
    {
        using var temp = new TempDirectory();
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        var source = Directory.CreateDirectory(temp.Combine("Belgeler")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "alt"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alfa");
        File.WriteAllText(Path.Combine(source, "alt", "b.txt"), "beta");
        using (var call = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: TestContext.Current.CancellationToken))
        {
            while (await call.ResponseStream.MoveNext(TestContext.Current.CancellationToken))
            {
            }
        }

        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        var restore = app.Restore;
        await app.UntilAsync(() => restore.Tree.Rows.Count == 1 && !restore.Tree.IsLoading, "the snapshot is shown");
        await app.OnUi(() =>
        {
            restore.Tree.ToggleCheckedCommand.Execute(restore.Tree.Rows[0]);
            restore.SelectedConflict = restore.ConflictChoices.Single(c => c.Policy == RestoreConflictPolicy.Overwrite);
        });
        var held = new FileStream(Path.Combine(source, "alt", "b.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            await app.OnUi(() => restore.RestoreCommand.ExecuteAsync(null));
        }
        finally
        {
            await held.DisposeAsync();
        }

        var result = await app.OnUi(() => (restore.ResultHeadline, restore.SkippedFiles.Single().Reason));
        await app.OnUi(() => restore.SkippedFiles.Single().TryAgainCommand.ExecuteAsync(null));

        Assert.Equal("1 dosya geri yüklendi, 1 dosya kullanımda", result.ResultHeadline);
        Assert.Equal("Dosya kullanımda olduğu için yazılamadı.", result.Reason);
        Assert.Equal("2 dosya geri yüklendi", await app.OnUi(() => restore.ResultHeadline));
    }

    [Fact]
    public async Task A_slow_restore_says_in_Turkish_about_how_long_is_left()
    {
        using var temp = new TempDirectory();
        await using var held = await HeldRestore.StartAsync(temp, AppLanguage.Turkish);
        var restore = held.App.Restore;

        held.Clock.Advance(TimeSpan.FromSeconds(20));
        await held.App.UntilAsync(() => restore.TimeLeftText.Length > 0, "the restore says how long is left");

        Assert.Equal("yaklaşık 3 dakika kaldı", await held.App.OnUi(() => restore.TimeLeftText));
    }

    [Fact]
    public async Task The_files_a_restore_writes_alongside_read_in_Turkish()
    {
        using var temp = new TempDirectory();
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        var source = Directory.CreateDirectory(temp.Combine("Belgeler")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "alfa");
        File.WriteAllText(Path.Combine(source, "b.txt"), "beta");
        using (var call = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: TestContext.Current.CancellationToken))
        {
            while (await call.ResponseStream.MoveNext(TestContext.Current.CancellationToken))
            {
            }
        }

        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        var restore = app.Restore;
        await app.UntilAsync(() => restore.Tree.Rows.Count == 1 && !restore.Tree.IsLoading, "the snapshot is shown");
        await app.OnUi(() => restore.Tree.ToggleCheckedCommand.Execute(restore.Tree.Rows[0]));

        await app.OnUi(() => restore.RestoreCommand.ExecuteAsync(null));

        Assert.Equal("2 dosya geri yüklendi", await app.OnUi(() => restore.ResultHeadline));
        Assert.Equal(
            "2 dosya zaten vardı; geri yüklenen kopyalar yanlarına yeni adlarla yazıldı, örneğin ad (1).uzantı.",
            await app.OnUi(() => restore.KeptBothText));
    }

    [Fact]
    public async Task The_diagnostics_total_reads_in_Turkish_with_Turkish_sizes()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        File.WriteAllText(Path.Combine(app.AppLogsDirectory, "app-20261203.log"), new string('a', 3072));
        File.WriteAllText(Path.Combine(app.AppLogsDirectory, "app-20261204.log"), new string('b', 1024));
        await app.OnUi(() => app.Diagnostics.CreateCommand.Execute(null));
        await app.UntilAsync(() => app.Diagnostics.Files.Count > 0, "the bundle's files are listed");

        await app.OnUi(() =>
        {
            foreach (var file in app.Diagnostics.Files.Where(f => !f.Name.StartsWith("app-logs/", StringComparison.Ordinal)))
            {
                file.IsIncluded = false;
            }
        });
        var two = await app.OnUi(() => app.Diagnostics.TotalText);
        await app.OnUi(() => app.Diagnostics.Files.Single(f => f.Name == "app-logs/app-20261204.log").IsIncluded = false);

        Assert.Equal("2 dosya · yaklaşık 4,0 KB", two);
        Assert.Equal("1 dosya · yaklaşık 3,0 KB", await app.OnUi(() => app.Diagnostics.TotalText));
    }

    [Fact]
    public async Task The_tray_says_in_Turkish_until_when_its_plans_are_paused_and_offers_to_resume()
    {
        using var temp = new TempDirectory();
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        var source = Directory.CreateDirectory(temp.Combine("Belgeler")).FullName;
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "create", "Belgeler", source, "--repo", "laptop", "--every", "1h")).ExitCode);
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        await app.UntilAsync(() => app.TrayIcon.Current?.Menu.Any(i => i.Text == "1 saat duraklat" && i.Invoke is not null) == true, "the tray offers to pause");

        await app.OnUi(() => app.Tray.PauseAllForAsync(TimeSpan.FromHours(1)));
        await app.UntilAsync(() => app.TrayIcon.Current is { Status: TrayStatus.Paused }, "the tray shows the pause");
        var menu = app.TrayIcon.Current!.Menu.Select(item => item.Text).ToList();

        Assert.Matches(TurkishPausedUntil(), menu[0]);
        Assert.Equal("Zamanlanmış yedekler o saatte kendiliğinden sürer.", menu[1]);
        Assert.Contains("Sürdür", menu);
    }

    [Fact]
    public async Task The_repository_remove_and_forget_key_dialogs_read_in_Turkish()
    {
        using var temp = new TempDirectory();
        await using var service = await ServiceTestHost.StartAsync();
        var path = temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        await app.UntilAsync(() => app.Repositories.Repositories.Any(r => r.Name == "laptop"), "the list shows laptop");
        var item = await app.OnUi(() => app.Repositories.Repositories.Single(r => r.Name == "laptop"));
        app.Confirmations.Choice = ConfirmationChoice.Cancel;

        await app.OnUi(() => app.Repositories.RemoveCommand.ExecuteAsync(item));
        await app.OnUi(() => app.Repositories.ForgetKeyCommand.ExecuteAsync(item));
        var (remove, forget) = (app.Confirmations.Requests[0], app.Confirmations.Requests[1]);

        Assert.Equal(
            ("laptop uygulamadan kaldırılacak", "Hedefteki yedekler silinmez; uygulama yalnızca bu depoyu tanımayı bırakır.", "Depo, parolası ya da kurtarma anahtarıyla yeniden eklenebilir.", "Depoyu kaldır", "Vazgeç"),
            (remove.Title, remove.Text, remove.Note, remove.Confirm, remove.Cancel));
        Assert.Equal(
            ("Depo anahtarı bu bilgisayardan silinecek", $"{path} deposundaki yedekler yerinde kalır, ama parola ya da kurtarma anahtarı yeniden girilene kadar bu bilgisayar depoyu açamaz.", "Bu deponun parolasını ya da kurtarma anahtarını biliyorum", "Anahtarı unut", "Vazgeç"),
            (forget.Title, forget.Text, forget.Acknowledgment, forget.Confirm, forget.Cancel));
    }

    [Fact]
    public async Task The_plan_delete_dialog_reads_in_Turkish()
    {
        using var temp = new TempDirectory();
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        var source = Directory.CreateDirectory(temp.Combine("Belgeler")).FullName;
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "create", "Belgeler", source, "--repo", "laptop")).ExitCode);
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        await app.OnUi(() => app.Plans.RefreshAsync());
        app.Confirmations.Choice = ConfirmationChoice.Cancel;

        await app.OnUi(() => app.Plans.Plans.Single().Actions.DeleteCommand.ExecuteAsync(app.Plans.Plans.Single()));
        var dialog = Assert.Single(app.Confirmations.Requests);

        Assert.Equal(
            ("“Belgeler” planı silinecek", "Zamanlama durur ve plan listeden kalkar. Planın aldığı anlık görüntüler “laptop” deposunda kalır; Geri yükle’den açılabilir.", "Planı sil", "Planı koru"),
            (dialog.Title, dialog.Text, dialog.Confirm, dialog.Cancel));
    }

    [Fact]
    public async Task The_recovery_key_says_Copied_and_Done_in_Turkish()
    {
        using var temp = new TempDirectory();
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        await app.UntilAsync(() => app.Repositories.Repositories.Any(r => r.Name == "laptop"), "the list shows laptop");
        var item = await app.OnUi(() => app.Repositories.Repositories.Single(r => r.Name == "laptop"));

        await app.OnUi(() => app.Repositories.NewRecoveryKeyAsync(item));
        var shown = await app.OnUi(() => app.Repositories.RecoveryKey!);
        var before = await app.OnUi(() => shown.CopyText);
        await app.OnUi(() => shown.Copy());

        Assert.Equal("Kopyala", before);
        Assert.Equal(("Kopyalandı", "Panoya kopyalandı."), await app.OnUi(() => (shown.CopyText, shown.Status)));

        // "Done" is the dialog's own button (its x:Uid resource), enabled once the key is said to be kept.
        Assert.Equal("Bitti", new ReswStrings(AppLanguage.Turkish).Text("RecoveryKeyDialog.PrimaryButtonText"));
    }

    [Fact]
    public async Task The_destination_checks_notices_are_in_Turkish_with_a_Turkish_month_and_date()
    {
        using var temp = new TempDirectory();
        var space = new FixedDestinationSpace(free: 10L * 1024 * 1024 * 1024, total: 100L * 1024 * 1024 * 1024);
        await using var service = await ServiceTestHost.StartAsync(services =>
        {
            ServiceTestHost.ReadLive(services);
            space.Replace(services);
        });
        var repositoryPath = temp.Combine("repo");
        var source = temp.Combine("Belgeler");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        using (var repository = await TestRepository.InitAsync(new Storage.LocalFileSystemBackend(repositoryPath), Password, TestContext.Current.CancellationToken))
        {
            await repository.BackupAsync(new BackupRequest([source]) { ForceReread = true }, TestContext.Current.CancellationToken);
        }

        var written = new DateTimeOffset(Directory.EnumerateFiles(Path.Combine(repositoryPath, "snapshots")).Max(File.GetLastWriteTimeUtc), TimeSpan.Zero);
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        await app.OnUi(() => app.Repositories.StartAdd());
        var form = await app.OnUi(() => app.Repositories.Add!);

        await app.OnUi(() => form.Path = repositoryPath);
        await app.UntilAsync(() => form.HasFoundRepository, "the destination check finds the repository");
        var found = await app.OnUi(() => form.FoundRepositoryText);
        await app.OnUi(() => form.Path = temp.Path);
        await app.UntilAsync(() => form.OtherFilesText.Length > 0, "the destination check finds other files");
        var other = await app.OnUi(() => (form.OtherFilesText, form.TooSmallText));

        var turkish = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
        var month = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.Local).ToString("Y", turkish);
        var lastWritten = TimeZoneInfo.ConvertTime(written, TimeZoneInfo.Local).ToString("g", turkish);
        Assert.Equal($"{repositoryPath} konumunda bir depo var: oluşturulma {month}, 1 anlık görüntü, son yazma {lastWritten}.", found);
        Assert.Equal(
            ($"{temp.Path} konumunda başka dosyalar var. Yeni bir depo için boş bir klasör gerekir.", "Küçük: yalnızca 10,0 GB boş. İlk yedek sığmayabilir."),
            other);
    }

    [Fact]
    public async Task Test_connection_says_connected_and_each_reason_in_Turkish()
    {
        using var temp = new TempDirectory();
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        await app.OnUi(() => app.Repositories.StartAdd());
        var form = await app.OnUi(() => app.Repositories.Add!);

        async Task<string> TestAsync(string path, string userName = "")
        {
            await app.OnUi(() =>
            {
                form.Path = path;
                form.ShareUserName = userName;
                form.SharePassword = userName.Length > 0 ? "wrong" : string.Empty;
            });
            await app.OnUi(() => form.TestConnectionCommand.ExecuteAsync(null));
            return await app.OnUi(() => form.ConnectionResult);
        }

        var missing = temp.Combine("missing", "repo");
        Assert.Equal("Bağlandı", await TestAsync(temp.Combine("repo")));
        Assert.Equal($"{missing} hedefi yok.", await TestAsync(missing));

        var unc = LoopbackShare.UncPathOf(temp.Combine("repo"));
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);
        Assert.Equal(
            $"{unc}: paylaşım kullanıcı adını ve parolayı kabul etmedi.",
            await TestAsync(unc, $"no-such-user-{Guid.NewGuid():N}"[..20]));
        var noShare = $@"\\localhost\sb-none-{Guid.NewGuid():N}"[..30] + @"\repo";
        Assert.Equal($"{noShare} konumuna ulaşılamıyor. Ağı ve sunucunun açık olduğunu denetleyin.", await TestAsync(noShare));
    }

    [Fact]
    public async Task A_running_prune_shows_its_step_in_Turkish()
    {
        using var temp = new TempDirectory();
        var hold = new HeldDeletes();
        await using var service = await ServiceTestHost.StartAsync(hold.Hook);
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        await using var app = await TestApp.StartAsync(service, language: AppLanguage.Turkish);
        await app.UntilAsync(() => app.Repositories.Repositories.Any(r => r.Name == "laptop"), "the list shows laptop");
        var item = await app.OnUi(() => app.Repositories.Repositories.Single(r => r.Name == "laptop"));

        var shown = await RepositoriesTests.PruneShowingActivityAsync(service, app, item, hold, "Budama: yeniden dizinleniyor");

        string[] steps =
        [
            "Budama: kullanılan veriler işaretleniyor",
            "Budama: planlanıyor",
            "Budama: yeniden paketleniyor",
            "Budama: yeniden dizinleniyor",
            "Budama: kullanılmayan veriler siliniyor",
        ];
        Assert.Contains(shown, steps.Contains);
        Assert.All(shown, text => Assert.True(text.Length == 0 || text == "Depo budanıyor" || steps.Contains(text), text));
    }

    [GeneratedRegex(@"^Duraklatıldı, (\d{2}\.\d{2}\.\d{4} )?\d{2}:\d{2} saatine kadar$")]
    private static partial Regex TurkishPausedUntil();

    [GeneratedRegex(@"^\d{2}\.\d{2}\.\d{4} \d{2}:\d{2}$")]
    private static partial Regex TurkishDateTime();
}
