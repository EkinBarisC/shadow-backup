using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;
using ShadowBackup.Service.State;

using static ShadowBackup.App.Tests.Harness.RunHistory;

namespace ShadowBackup.App.Tests;

public sealed class ActivityTests
{
    private const string Password = "correct horse battery staple";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_history_lists_runs_newest_first_and_explains_skipped_interrupted_retention_and_maintenance_runs()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var documents = (Guid.NewGuid(), "Documents");
        var backup = Run(Monday, plan: documents, duration: TimeSpan.FromSeconds(95));
        backup.Files = 1234;
        backup.BytesRead = 5 * 1024 * 1024;
        backup.BytesAdded = 1024;
        await PlantAsync(service,
            backup,
            Run(Monday.AddMinutes(2), plan: documents, kind: RunKindValue.Forget, trigger: "retention"),
            Run(Monday.AddHours(1), kind: RunKindValue.Prune, trigger: "schedule"),
            Run(Monday.AddHours(2), plan: documents, status: RunStatusValue.Skipped, trigger: "schedule", error: "The PC is on battery power."),
            Run(Monday.AddHours(3), plan: documents, status: RunStatusValue.Interrupted, trigger: "catch-up", error: "The service stopped."));
        await using var app = await TestApp.StartAsync(service);

        await app.OnUi(() => app.Activity.RefreshAsync());
        var rows = await app.OnUi(() => app.Activity.Runs.ToList());

        Assert.Equal(["Backup", "Backup", "Prune", "Forget", "Backup"], rows.Select(r => r.Kind));
        Assert.Equal(["Interrupted", "Skipped", "Succeeded", "Succeeded", "Succeeded"], rows.Select(r => r.Outcome));
        Assert.Equal(["Catch-up", "Scheduled", "Scheduled", "Retention", "Manual"], rows.Select(r => r.Trigger));
        Assert.Equal(["Documents", "Documents", "No plan", "Documents", "Documents"], rows.Select(r => r.Plan));
        Assert.Equal(
            [
                "The service stopped in the middle of this run (a shutdown, a crash or a power loss). The next backup reuses the data it already stored.",
                "A condition held this scheduled run back: The PC is on battery power. The plan runs once the condition clears.",
                "Repository maintenance the service runs on its own schedule.",
                "Applied the plan's retention policy after its backup.",
                string.Empty,
            ],
            rows.Select(r => r.Explanation));
        Assert.Equal("1 min 35 s", rows[^1].Duration);
        Assert.Equal("1,234 files, 5.0 MB read, 1.0 KB added", rows[^1].Summary);
        Assert.All(rows, r => Assert.NotEmpty(r.StartedAt));
    }

    [Fact]
    public async Task Each_run_carries_an_outcome_tone_so_failures_stand_out()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await PlantAsync(service,
            Run(Monday),
            Run(Monday.AddHours(1), status: RunStatusValue.CompletedWithWarnings),
            Run(Monday.AddHours(2), status: RunStatusValue.Failed, error: "The repository is gone."),
            Run(Monday.AddHours(3), status: RunStatusValue.Skipped, trigger: "schedule", error: "The PC is on battery power."),
            Run(Monday.AddHours(4), status: RunStatusValue.Cancelled),
            Run(Monday.AddHours(5), status: RunStatusValue.Interrupted, error: "The service stopped."));
        await using var app = await TestApp.StartAsync(service);

        await app.OnUi(() => app.Activity.RefreshAsync());
        var rows = await app.OnUi(() => app.Activity.Runs.ToList());

        Assert.Equal(
            [RunTone.Error, RunTone.Neutral, RunTone.Neutral, RunTone.Error, RunTone.Warning, RunTone.Success],
            rows.Select(r => r.Tone));
    }

    [Fact]
    public async Task Scrolling_to_the_end_loads_the_next_page_once_until_the_history_is_all_shown()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var history = Enumerable.Range(0, 120).Select(i => Run(Monday.AddMinutes(-i))).ToArray();
        await PlantAsync(service, history);
        await using var app = await TestApp.StartAsync(service);
        await app.OnUi(() => app.Activity.PageSize = 50);

        await app.OnUi(() => app.Activity.RefreshAsync());
        var first = await app.OnUi(() => (app.Activity.Runs.Count, app.Activity.HasMoreRuns));
        await PlantAsync(service, Run(Monday.AddDays(1)));

        // The list asks twice as it reaches the end; the page loads once.
        await app.OnUi(() => Task.WhenAll(app.Activity.LoadMoreAsync(), app.Activity.LoadMoreAsync()));
        var second = await app.OnUi(() => app.Activity.Runs.Count);
        await app.OnUi(() => app.Activity.LoadMoreAsync());
        var third = await app.OnUi(() => (app.Activity.Runs.Count, app.Activity.HasMoreRuns));
        await app.OnUi(() => app.Activity.LoadMoreAsync());

        Assert.Equal((50, true), first);
        Assert.Equal(100, second);
        Assert.Equal((120, false), third);
        Assert.Equal(history.Select(r => r.Id.ToString("D")), await app.OnUi(() => app.Activity.Runs.Select(r => r.Id).ToList()));
    }

    [Fact]
    public async Task Details_of_a_run_with_thousands_of_warnings_show_them_a_page_at_a_time_and_search_them_without_blocking_the_UI()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var run = Run(Monday, status: RunStatusValue.Failed, error: "The repository became unreachable.");
        await PlantAsync(service, run);
        await PlantWarningsAsync(service, run, [.. Enumerable.Range(0, 5000).Select(i => ($@"C:\Data\file{i}.txt", "Skipped: in use"))]);
        var small = Run(Monday.AddDays(-1), status: RunStatusValue.CompletedWithWarnings);
        await PlantAsync(service, small);
        await PlantWarningsAsync(service, small, (@"C:\Data\one.txt", "Skipped: in use"));
        await using var app = await TestApp.StartAsync(service);

        // The budget is for the thousands of warnings, not for the first details ever opened: that one pays for loading
        // and compiling the code behind them (tens of ms alone, hundreds while the whole suite runs at once).
        await app.OnUi(() => app.Activity.OpenRunAsync(small.Id.ToString()));
        app.Ui.ResetLongestWorkItem();

        await app.OnUi(() => app.Activity.OpenRunAsync(run.Id.ToString()));
        var details = await app.OnUi(() => app.Activity.Details!);
        var opened = await app.OnUi(() => (details.Run.Outcome, details.Error, details.WarningCount, details.Warnings.Count, details.HasMoreWarnings));
        await app.OnUi(() => details.LoadMoreWarningsAsync());
        var scrolled = await app.OnUi(() => details.Warnings.Count);
        await app.OnUi(() => details.WarningSearch = "FILE42");
        await app.UntilAsync(() => details.Warnings.Count == 111 && !details.IsLoadingWarnings, "the search shows the 111 matching warnings");

        Assert.Equal(("Failed", "The repository became unreachable.", "5,000 warnings", 200, true), opened);
        Assert.Equal(400, scrolled);
        Assert.Equal(@"C:\Data\file42.txt", await app.OnUi(() => details.Warnings[0].Path));
        Assert.Equal("Skipped: in use", await app.OnUi(() => details.Warnings[0].Message));
        Assert.False(await app.OnUi(() => details.HasMoreWarnings));
        Assert.True(app.Ui.LongestWorkItem < TimeSpan.FromMilliseconds(250), $"The UI thread was blocked for {app.Ui.LongestWorkItem.TotalMilliseconds:0} ms.");
    }

    [Fact]
    public async Task The_details_panel_says_it_is_open_until_it_is_closed()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var run = Run(Monday, status: RunStatusValue.Succeeded);
        await PlantAsync(service, run);
        await using var app = await TestApp.StartAsync(service);
        var changes = new List<bool>();
        await app.OnUi(() => app.Activity.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ActivityViewModel.IsDetailsOpen))
            {
                changes.Add(app.Activity.IsDetailsOpen);
            }
        });

        var before = await app.OnUi(() => app.Activity.IsDetailsOpen);
        await app.OnUi(() => app.Activity.OpenRunAsync(run.Id.ToString()));
        var opened = await app.OnUi(() => app.Activity.IsDetailsOpen);
        await app.OnUi(() => app.Activity.CloseDetails());

        Assert.False(before);
        Assert.True(opened);
        Assert.False(await app.OnUi(() => app.Activity.IsDetailsOpen));
        Assert.False(changes[^1]);
    }

    [Fact]
    public async Task Copy_puts_every_matching_warning_on_the_clipboard_and_export_saves_them_all_as_CSV()
    {
        using var temp = new TempDirectory();
        await using var service = await ServiceTestHost.StartAsync();
        var run = Run(Monday, status: RunStatusValue.CompletedWithWarnings);
        await PlantAsync(service, run);
        await PlantWarningsAsync(service, run,
            (@"C:\Data\a.txt", "Skipped: in use"),
            ("C:\\Photos\\b, \"best\".jpg", "Skipped: access denied"),
            (string.Empty, "Read live: the shadow copy could not be created"));
        await using var app = await TestApp.StartAsync(service);
        await app.OnUi(() => app.Activity.OpenRunAsync(run.Id.ToString()));
        var details = await app.OnUi(() => app.Activity.Details!);
        await app.OnUi(() => details.WarningPageSize = 1);

        await app.OnUi(() => details.CopyWarningsAsync());
        var all = app.Clipboard.Text;
        await app.OnUi(() => details.WarningSearch = "skipped");
        await app.UntilAsync(() => !details.IsLoadingWarnings, "the search has loaded");
        await app.OnUi(() => details.CopyWarningsAsync());
        var skipped = app.Clipboard.Text;

        app.Pickers.NextSaveFile = null;
        await app.OnUi(() => details.ExportWarningsAsync());
        var cancelled = await app.OnUi(() => details.ExportResult);
        app.Pickers.NextSaveFile = temp.Combine("warnings.csv");
        await app.OnUi(() => details.WarningSearch = string.Empty);
        await app.OnUi(() => details.ExportWarningsAsync());

        Assert.Equal(
            "C:\\Data\\a.txt\tSkipped: in use\r\nC:\\Photos\\b, \"best\".jpg\tSkipped: access denied\r\nRead live: the shadow copy could not be created\r\n",
            all);
        Assert.Equal("C:\\Data\\a.txt\tSkipped: in use\r\nC:\\Photos\\b, \"best\".jpg\tSkipped: access denied\r\n", skipped);
        Assert.Empty(cancelled);
        Assert.Equal($"warnings-{run.Id.ToString()[..8]}.csv", app.Pickers.SuggestedSaveFileNames[^1]);
        Assert.Equal(
            [
                "Path,Message",
                @"C:\Data\a.txt,Skipped: in use",
                "\"C:\\Photos\\b, \"\"best\"\".jpg\",Skipped: access denied",
                ",Read live: the shadow copy could not be created",
            ],
            await File.ReadAllLinesAsync(temp.Combine("warnings.csv"), Ct));
        Assert.Equal($"Saved 3 warnings to {temp.Combine("warnings.csv")}", await app.OnUi(() => details.ExportResult));
    }

    [Fact]
    public async Task Opening_a_running_run_shows_its_live_progress_until_it_ends_and_then_how_it_ended()
    {
        using var temp = new TempDirectory();
        var gate = GatedFileSystem.ForFileNamed("slow.bin");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        var source = Directory.CreateDirectory(temp.Combine("Documents")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "b.txt"), "bravo");
        File.WriteAllBytes(Path.Combine(source, "slow.bin"), TestData.Random(100_000, 1));
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        using var backup = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: Ct);
        await gate.Reached.WaitAsync(Ct);
        await using var app = await TestApp.StartAsync(service);

        await app.OnUi(() => app.Activity.RefreshAsync());
        var row = await app.OnUi(() => app.Activity.Runs.Single());
        await app.OnUi(() => app.Activity.OpenRunAsync(row.Id));
        var details = await app.OnUi(() => app.Activity.Details!);
        await app.UntilAsync(() => details.Progress.Length > 0, "the details show the run's progress");
        var running = await app.OnUi(() => (details.IsRunning, details.Run.Outcome, details.Progress));
        gate.Release();
        await app.UntilAsync(() => !details.IsRunning, "the details show that the run ended");

        Assert.Equal("Running", row.Outcome);
        Assert.True(running.IsRunning);
        Assert.Equal("Running", running.Outcome);
        Assert.Matches(@"^\d+ files, .+ read$", running.Progress);
        Assert.Equal("Succeeded", await app.OnUi(() => details.Run.Outcome));
        Assert.StartsWith("3 files, 97.7 KB read, ", await app.OnUi(() => details.Run.Summary), StringComparison.Ordinal);
        Assert.Empty(await app.OnUi(() => details.Progress));
        Assert.Equal("Succeeded", await app.OnUi(() => app.Activity.Runs.Single().Outcome));
    }

    [Fact]
    public void Every_kind_status_and_trigger_has_words()
    {
        var strings = new ReswStrings();
        string[] triggers = ["manual", "schedule", "catch-up", "drive-connect", "retention", "something-new"];

        Assert.All(System.Enum.GetValues<RunKind>(), kind => Assert.NotEmpty(RunText.Kind(strings, kind)));
        Assert.All(System.Enum.GetValues<RunStatus>(), status => Assert.NotEmpty(RunText.Outcome(strings, status)));
        Assert.Equal(
            ["Manual", "Scheduled", "Catch-up", "Drive connected", "Retention", "something-new"],
            triggers.Select(t => RunText.Trigger(strings, t)));
    }

    [Fact]
    public async Task The_history_follows_runs_as_they_start_and_end_within_the_filters()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        using var temp = new TempDirectory();
        await service.RegisterRepositoryAsync(temp.Combine("repo"), "laptop", Password);
        var source = temp.Combine("Docs");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "create", "Docs", source, "--repo", "laptop")).ExitCode);
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.Session.Live.Plans.Count == 1, "the app knows the plan");
        await app.OnUi(() => app.Activity.RefreshAsync());
        await app.OnUi(() => app.Activity.SelectedKind = app.Activity.KindChoices.Single(choice => choice.Value == RunKind.Backup));
        await app.UntilAsync(() => !app.Activity.IsLoading, "the filtered history loaded");

        var run = service.Cli().RunAsync("plan", "run", "Docs");
        await gate.Reached;
        await app.UntilAsync(() => app.Activity.Runs.Count == 1, "the started run shows");
        var running = await app.OnUi(() => app.Activity.Runs[0]);
        gate.Release();
        Assert.Equal(ExitCode.Success, (await run).ExitCode);
        await app.UntilAsync(() => app.Activity.Runs.Count == 1 && !app.Activity.Runs[0].IsRunning, "the run's row shows how it ended");
        await app.UntilAsync(() => app.Session.Live.ActiveRuns.Count == 0, "the retention forget after the backup ended");

        // A run outside the filters does not show.
        await app.OnUi(() => app.Activity.SelectedOutcome = app.Activity.OutcomeChoices.Single(choice => choice.Value == RunStatus.Failed));
        await app.UntilAsync(() => !app.Activity.IsLoading && app.Activity.Runs.Count == 0, "the failed-only history loaded");
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "run", "Docs")).ExitCode);
        await app.UntilAsync(() => app.Session.Live.Plans.Values.Single().LastRun?.Id is { } last && last != running.Id, "the app saw the second backup end");
        await Task.Delay(200, Ct);

        Assert.Equal(("Running", "Backup", "Docs"), (running.Outcome, running.Kind, running.Plan));
        Assert.Empty(await app.OnUi(() => app.Activity.Runs.ToList()));
        await app.OnUi(() => app.Activity.SelectedOutcome = app.Activity.OutcomeChoices[0]);
        await app.UntilAsync(() => !app.Activity.IsLoading, "the backup history loaded");
        var rows = await app.OnUi(() => app.Activity.Runs.ToList());
        Assert.Equal(2, rows.Count);
        Assert.Equal(running.Id, rows[1].Id);
        Assert.Equal(["Succeeded", "Succeeded"], rows.Select(r => r.Outcome));
    }

    [Fact]
    public async Task Each_filter_narrows_the_history_and_All_widens_it_again()
    {
        using var temp = new TempDirectory();
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(temp.Combine("laptop"), "laptop", Password);
        await service.RegisterRepositoryAsync(temp.Combine("nas"), "nas", Password);
        var source = Directory.CreateDirectory(temp.Combine("Documents")).FullName;
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "create", "Documents", source, "--repo", "nas")).ExitCode);
        var plan = (await service.PlansClient().GetAsync(new GetPlanRequest { Plan = "Documents" }, cancellationToken: Ct)).Plan;
        var repositories = (await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories;
        var nas = repositories.Single(r => r.Name == "nas");
        var noon = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        RunRecord Into(RunRecord run, string repository)
        {
            run.RepositoryId = Guid.Parse(repositories.Single(r => r.Name == repository).Id);
            run.RepositoryName = repository;
            return run;
        }

        var planned = Into(Run(noon, plan: (Guid.Parse(plan.Id), "Documents")), "nas");
        var verify = Into(Run(noon.AddDays(1), kind: RunKindValue.Verify, trigger: "schedule"), "nas");
        var failed = Into(Run(noon.AddDays(2), status: RunStatusValue.Failed, error: "The repository is not reachable."), "laptop");
        var restore = Into(Run(noon.AddDays(3), kind: RunKindValue.Restore), "laptop");
        await PlantAsync(service, planned, verify, failed, restore);
        await using var app = await TestApp.StartAsync(service);
        await app.OnUi(() => app.Activity.RefreshAsync());

        async Task FilterAsync(Action change, params RunRecord[] expected)
        {
            var ids = expected.Select(r => r.Id.ToString("D")).ToList();
            await app.OnUi(change);
            await app.UntilAsync(() => app.Activity.Runs.Select(r => r.Id).SequenceEqual(ids), $"Activity shows {ids.Count} runs");
        }

        Assert.Equal(["All plans", "Documents"], await app.OnUi(() => app.Activity.PlanChoices.Select(c => c.Title).ToList()));
        Assert.Equal(["All repositories", "laptop", "nas"], await app.OnUi(() => app.Activity.RepositoryChoices.Select(c => c.Title).ToList()));
        Assert.Equal("All kinds", await app.OnUi(() => app.Activity.KindChoices[0].Title));
        Assert.Equal("All outcomes", await app.OnUi(() => app.Activity.OutcomeChoices[0].Title));

        await FilterAsync(() => app.Activity.SelectedPlan = app.Activity.PlanChoices[1], planned);
        await FilterAsync(() => app.Activity.SelectedPlan = app.Activity.PlanChoices[0], restore, failed, verify, planned);
        await FilterAsync(() => app.Activity.SelectedRepository = app.Activity.RepositoryChoices.Single(c => c.Title == "nas"), verify, planned);
        await FilterAsync(() => app.Activity.SelectedKind = app.Activity.KindChoices.Single(c => c.Title == "Verify"), verify);
        await FilterAsync(
            () =>
            {
                app.Activity.SelectedRepository = app.Activity.RepositoryChoices[0];
                app.Activity.SelectedKind = app.Activity.KindChoices[0];
                app.Activity.SelectedOutcome = app.Activity.OutcomeChoices.Single(c => c.Title == "Failed");
            },
            failed);
        await FilterAsync(
            () =>
            {
                app.Activity.SelectedOutcome = app.Activity.OutcomeChoices[0];
                app.Activity.FromDate = noon.AddDays(1).ToLocalTime().Date;
                app.Activity.ToDate = noon.AddDays(2).ToLocalTime().Date;
            },
            failed, verify);
        await FilterAsync(() => app.Activity.ClearFilters(), restore, failed, verify, planned);
    }
}
