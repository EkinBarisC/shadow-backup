using System.Security.AccessControl;
using System.Security.Principal;

using ShadowBackup.App.Shell;
using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

public sealed class PlansTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task A_plan_created_in_the_form_is_saved_by_the_service_and_editing_it_round_trips()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var documents = CreateSource("Documents");
        var photos = CreateSource("Photos");
        await using var app = await TestApp.StartAsync(service);
        app.Pickers.NextFolders.Enqueue(documents);
        app.Pickers.NextFolders.Enqueue(photos);

        await app.OnUi(() => app.Plans.NewPlanAsync());
        var editor = await app.OnUi(() => app.Plans.Editor!);
        await app.OnUi(async () =>
        {
            editor.Name = "Docs";
            await editor.AddSourceAsync();
            await editor.AddSourceAsync();
            editor.ExcludePresetChoices.Single(p => p.Key == ExcludePresets.NodeModules).IsSelected = true;
            editor.CustomExcludes = "*.bak\r\n\r\n  **\\Secret  ";
            var interval = editor.AddTrigger();
            interval.SetKind(TriggerKind.Interval);
            interval.Every = 2;
            interval.SetUnit(IntervalUnit.Hours);
            editor.AddTrigger().Time = new TimeSpan(21, 30, 0);
            var weekly = editor.AddTrigger();
            weekly.SetKind(TriggerKind.Weekly);
            weekly.Time = new TimeSpan(8, 15, 0);
            weekly.Days.Single(d => d.Day == Weekday.Monday).IsSelected = true;
            weekly.Days.Single(d => d.Day == Weekday.Friday).IsSelected = true;
            editor.NotOnBattery = true;
            editor.KeepDaily = 14;
            editor.KeepMonthly = double.NaN;
            editor.IncludeCloudOnlyFiles = true;
        });
        var repository = await app.OnUi(() => editor.SelectedRepository?.Title);
        var saved = await app.OnUi(() => app.Plans.SaveEditorAsync());

        Assert.Equal("laptop", repository);
        Assert.True(saved, await app.OnUi(() => editor.ErrorMessage));
        Assert.Null(await app.OnUi(() => app.Plans.Editor));
        var plan = await GetPlanAsync(service, "Docs");
        Assert.Equal([documents, photos], plan.Definition.Sources);
        Assert.Equal(["node_modules", "*.bak", "**\\Secret"], plan.Definition.Excludes);
        Assert.Equal(
            [
                new PlanTrigger { Interval = new IntervalTrigger { Every = Google.Protobuf.WellKnownTypes.Duration.FromTimeSpan(TimeSpan.FromHours(2)) } },
                new PlanTrigger { Daily = new DailyTrigger { MinuteOfDay = (21 * 60) + 30 } },
                new PlanTrigger { Weekly = new WeeklyTrigger { MinuteOfDay = (8 * 60) + 15, Days = { Weekday.Monday, Weekday.Friday } } },
            ],
            plan.Definition.Triggers);
        Assert.Equal(new PlanConditions { NotOnBattery = true, IdleMinutes = 10, IdleMaxWaitMinutes = 240 }, plan.Definition.Conditions);
        Assert.Equal(new Contracts.RetentionPolicy { KeepLast = 0, KeepHourly = 24, KeepDaily = 14, KeepWeekly = 12 }, plan.Definition.Retention);
        Assert.True(plan.Definition.IncludeCloudOnlyFiles);

        var row = await app.OnUi(() => Assert.Single(app.Plans.Plans));
        // An administrator sees every plan's owner, their own too.
        var owner = Elevation.IsElevated ? $"Owner: {WindowsIdentity.GetCurrent().Name}" : string.Empty;
        Assert.Equal(("Docs", "laptop", "Active", "Never backed up", owner), (row.Name, row.Repository, row.Status, row.LastResult, row.Owner));
        Assert.Equal(plan.NextRunAt.ToDateTimeOffset().ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture), row.NextRun);

        // Editing shows the plan as saved; the changes round-trip.
        await app.OnUi(() => app.Plans.EditAsync(row));
        var edit = await app.OnUi(() => app.Plans.Editor!);
        var loaded = await app.OnUi(() => (
            edit.IsNew,
            edit.Name,
            Sources: string.Join("|", edit.Sources.Select(s => s.Path)),
            Presets: string.Join("|", edit.ExcludePresetChoices.Where(p => p.IsSelected).Select(p => p.Key)),
            edit.CustomExcludes,
            Triggers: string.Join("|", edit.Triggers.Select(t => $"{t.Kind.Value} {t.Every} {t.Unit.Value} {t.Time} {string.Concat(t.Days.Where(d => d.IsSelected).Select(d => (int)d.Day))}")),
            edit.SelectedRepository?.Title,
            edit.NotOnBattery,
            Retention: (edit.KeepLast, edit.KeepHourly, edit.KeepDaily, edit.KeepWeekly, edit.KeepMonthly, edit.KeepYearly),
            edit.IncludeCloudOnlyFiles));
        Assert.Equal(
            (false, "Docs", $"{documents}|{photos}", ExcludePresets.NodeModules, "*.bak" + Environment.NewLine + "**\\Secret",
                $"Interval 2 Hours 12:00:00 |Daily 1 Hours 21:30:00 |Weekly 1 Hours 08:15:00 15", "laptop", true,
                (0d, 24d, 14d, 12d, double.NaN, double.NaN), true),
            loaded);

        await app.OnUi(() =>
        {
            edit.Name = "Documents";
            edit.RemoveSource(edit.Sources[1]);
            edit.RemoveTrigger(edit.Triggers[0]);
            edit.KeepYearly = 3;
        });
        Assert.True(await app.OnUi(() => app.Plans.SaveEditorAsync()));

        var edited = await GetPlanAsync(service, plan.Id);
        Assert.Equal(("Documents", documents, 2, 3u), (edited.Definition.Name, string.Join("|", edited.Definition.Sources), edited.Definition.Triggers.Count, edited.Definition.Retention.KeepYearly));
        Assert.Equal(["Documents"], await app.OnUi(() => app.Plans.Plans.Select(p => p.Name).ToList()));
    }

    [Fact]
    public async Task Wait_until_idle_is_offered_with_the_default_idle_time_and_longest_wait_and_round_trips()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var documents = CreateSource("Documents");
        await using var app = await TestApp.StartAsync(service);
        app.Pickers.NextFolders.Enqueue(documents);

        await app.OnUi(() => app.Plans.NewPlanAsync());
        var editor = await app.OnUi(() => app.Plans.Editor!);
        var offered = await app.OnUi(() => (editor.WaitForIdle, editor.IdleMinutes, editor.IdleMaxWaitMinutes));
        await app.OnUi(async () =>
        {
            editor.Name = "Docs";
            await editor.AddSourceAsync();
            editor.WaitForIdle = true;
            editor.IdleMinutes = 20;
        });
        Assert.True(await app.OnUi(() => app.Plans.SaveEditorAsync()), await app.OnUi(() => editor.ErrorMessage));
        var plan = await GetPlanAsync(service, "Docs");
        var row = await app.OnUi(() => Assert.Single(app.Plans.Plans));
        await app.OnUi(() => app.Plans.EditAsync(row));
        var edit = await app.OnUi(() => app.Plans.Editor!);
        var loaded = await app.OnUi(() => (edit.WaitForIdle, edit.IdleMinutes, edit.IdleMaxWaitMinutes));

        Assert.Equal((false, 10d, 240d), offered);
        Assert.Equal(new PlanConditions { WaitForIdle = true, IdleMinutes = 20, IdleMaxWaitMinutes = 240 }, plan.Definition.Conditions);
        Assert.Equal((true, 20d, 240d), loaded);
    }

    [Fact]
    public async Task A_source_the_standard_user_cannot_read_shows_the_services_error_on_that_source()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var readable = CreateSource("Documents");
        var secret = CreateSource("Secret");
        await using var app = await TestApp.StartAsync(service);
        using var deny = DenyRead(secret);

        await app.OnUi(() => app.Plans.NewPlanAsync());
        var editor = await app.OnUi(() => app.Plans.Editor!);
        await app.OnUi(() =>
        {
            editor.Name = "Docs";
            editor.AddSource(readable);
            editor.AddSource(secret);
        });
        var saved = await app.OnUi(() => app.Plans.SaveEditorAsync());

        Assert.False(saved);
        Assert.Same(editor, await app.OnUi(() => app.Plans.Editor));
        Assert.Equal(
            [(readable, string.Empty), (secret, $"Your account cannot read '{secret}'.")],
            await app.OnUi(() => editor.Sources.Select(s => (s.Path, s.Error)).ToList()));
        Assert.Equal((string.Empty, string.Empty), await app.OnUi(() => (editor.ErrorMessage, editor.NameError)));
        Assert.Empty((await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct)).Plans);
    }

    [Fact]
    public async Task The_services_errors_show_on_the_field_that_failed_and_clear_when_the_plan_saves()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var documents = CreateSource("Documents");
        var missing = _temp.Combine("Nowhere");
        await using var app = await TestApp.StartAsync(service);
        await CreatePlanAsync(app, "Docs", documents);

        await app.OnUi(() => app.Plans.NewPlanAsync());
        var editor = await app.OnUi(() => app.Plans.Editor!);
        await app.OnUi(() =>
        {
            editor.Name = "docs";
            editor.AddSource(documents);
            editor.AddSource(missing);
        });
        await app.OnUi(() => app.Plans.SaveEditorAsync());
        var taken = await app.OnUi(() => editor.NameError);
        await app.OnUi(() => editor.Name = "Other");
        await app.OnUi(() => app.Plans.SaveEditorAsync());
        var errors = await app.OnUi(() => (editor.NameError, Missing: editor.Sources[1].Error, Documents: editor.Sources[0].Error));
        await app.OnUi(() =>
        {
            editor.RemoveSource(editor.Sources[1]);
            editor.KeepLast = editor.KeepHourly = editor.KeepDaily = editor.KeepWeekly = editor.KeepMonthly = editor.KeepYearly = 0;
        });
        await app.OnUi(() => app.Plans.SaveEditorAsync());
        var keepsNothing = await app.OnUi(() => (editor.RetentionError, editor.Sources[0].Error));
        await app.OnUi(() =>
        {
            editor.KeepDaily = 7;
            var weekly = editor.AddTrigger();
            weekly.SetKind(TriggerKind.Weekly);
        });
        await app.OnUi(() => app.Plans.SaveEditorAsync());
        var noDays = await app.OnUi(() => (editor.TriggersError, editor.RetentionError));
        await app.OnUi(() => editor.Triggers[0].Days[2].IsSelected = true);
        var saved = await app.OnUi(() => app.Plans.SaveEditorAsync());

        Assert.Equal("A plan named 'docs' already exists. Choose another name.", taken);
        Assert.Equal((string.Empty, $"No folder or file exists at '{missing}'.", string.Empty), errors);
        Assert.Equal(("A retention policy must keep at least one snapshot.", string.Empty), keepsNothing);
        Assert.Equal(("A weekly trigger needs one or more different days of the week.", string.Empty), noDays);
        Assert.True(saved);
        Assert.Equal(["Docs", "Other"], await app.OnUi(() => app.Plans.Plans.Select(p => p.Name).ToList()));
    }

    [Fact]
    public async Task The_drive_connect_trigger_is_offered_only_for_a_repository_on_a_removable_disk()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await service.RegisterRepositoryAsync(_temp.Combine("usb-repo"), "usb", Password);
        await using (var db = StateDatabase.Open(service.DataDirectory))
        {
            db.Repositories.Single(r => r.Name == "usb").DestinationKind = Service.State.DestinationKind.External;
            await db.SaveChangesAsync(Ct);
        }

        var documents = CreateSource("Documents");
        await using var app = await TestApp.StartAsync(service);
        await app.OnUi(() => app.Plans.NewPlanAsync());
        var editor = await app.OnUi(() => app.Plans.Editor!);
        RepositoryChoice Choice(string name) => editor.RepositoryChoices.Single(r => r.Title == name);

        var offered = new List<bool>();
        await app.OnUi(() =>
        {
            editor.Name = "Docs";
            editor.AddSource(documents);
            editor.SelectedRepository = Choice("laptop");
            offered.Add(editor.CanRunOnDriveConnect);
            editor.SelectedRepository = Choice("usb");
            offered.Add(editor.CanRunOnDriveConnect);
            editor.RunOnDriveConnect = true;
            editor.SelectedRepository = Choice("laptop");
            offered.Add(editor.RunOnDriveConnect);
            editor.SelectedRepository = Choice("usb");
            editor.RunOnDriveConnect = true;
        });
        Assert.True(await app.OnUi(() => app.Plans.SaveEditorAsync()), await app.OnUi(() => editor.ErrorMessage));
        var row = await app.OnUi(() => app.Plans.Plans.Single());
        await app.OnUi(() => app.Plans.EditAsync(row));
        var reopened = await app.OnUi(() => (app.Plans.Editor!.CanRunOnDriveConnect, app.Plans.Editor.RunOnDriveConnect, app.Plans.Editor.Triggers.Count));

        Assert.Equal([false, true, false], offered);
        var plan = await GetPlanAsync(service, "Docs");
        Assert.Equal([new PlanTrigger { DriveConnect = new DriveConnectTrigger() }], plan.Definition.Triggers);
        Assert.Equal(("usb", "When its drive is connected"), (row.Repository, row.NextRun));
        Assert.Equal((true, true, 0), reopened);
    }

    [Fact]
    public async Task The_retention_summary_says_in_words_what_the_policy_keeps()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        await app.OnUi(() => app.Plans.NewPlanAsync());
        var editor = await app.OnUi(() => app.Plans.Editor!);

        var summaries = new List<string> { await app.OnUi(() => editor.RetentionSummary) };
        await app.OnUi(() =>
        {
            void Set(double last, double hourly, double daily, double weekly, double monthly, double yearly)
            {
                (editor.KeepLast, editor.KeepHourly, editor.KeepDaily, editor.KeepWeekly, editor.KeepMonthly, editor.KeepYearly) = (last, hourly, daily, weekly, monthly, yearly);
                summaries.Add(editor.RetentionSummary);
            }

            Set(1, 1, 1, 1, 1, 1);
            Set(5, 0, 0, 0, 0, 0);
            Set(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, 0);
            Set(0, 0, 7, 0, 0, 2);
            Set(0, 0, 0, 0, 0, 0);
        });

        Assert.Equal(
            [
                "Keeps one an hour for the last 24 hours, one a day for the last 30 days, one a week for the last 12 weeks, one a month for the last 60 months and one a year forever.",
                "Keeps the last snapshot, one for the last hour, one for the last day, one for the last week, one for the last month and one for the last year.",
                "Keeps the last 5 snapshots.",
                "Keeps every snapshot, one an hour forever, one a day forever, one a week forever and one a month forever.",
                "Keeps one a day for the last 7 days and one a year for the last 2 years.",
                "Keeps no snapshots.",
            ],
            summaries);
    }

    [Fact]
    public async Task Pause_resume_back_up_now_and_delete_act_on_the_plan_and_its_recent_runs_are_shown()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var documents = CreateSource("Documents");
        await using var app = await TestApp.StartAsync(service);
        await CreatePlanAsync(app, "Docs", editor => editor.AddTrigger().Time = new TimeSpan(21, 0, 0), documents);
        await CreatePlanAsync(app, "Photos", CreateSource("Photos"));
        PlanItem Docs() => app.Plans.Plans.Single(p => p.Name == "Docs");

        await app.OnUi(() => app.Plans.PauseAsync(Docs()));
        var paused = await app.OnUi(() => (Docs().Status, Docs().NextRun, Docs().IsPaused));
        var pausedInService = (await GetPlanAsync(service, "Docs")).Paused;
        await app.OnUi(() => app.Plans.ResumeAsync(Docs()));
        var resumed = await app.OnUi(() => (Docs().Status, Docs().NextRun, Docs().IsPaused));
        var next = (await GetPlanAsync(service, "Docs")).NextRunAt.ToDateTimeOffset().ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture);

        await app.OnUi(() => app.Plans.RunNowAsync(Docs()));
        var running = await app.OnUi(() => Docs().LastResult);

        // The list follows the run on the event feed: no refresh needed.
        await app.UntilAsync(() => Docs().LastResult.StartsWith("Succeeded, ", StringComparison.Ordinal), "the list shows the backup's result once it ended");
        var lastResult = await app.OnUi(() => Docs().LastResult);
        await app.OnUi(() => app.Plans.ShowRecentRunsAsync(Docs()));
        var recent = await app.OnUi(() => app.Plans.RecentRuns.Select(r => (r.Kind, r.Outcome, r.Plan)).ToList());

        // "Delete" asks first: declining keeps the plan, confirming deletes it.
        app.Confirmations.Choice = ConfirmationChoice.Cancel;
        await app.OnUi(() => Docs().Actions.DeleteCommand.ExecuteAsync(Docs()));
        var (title, confirmation) = (app.Confirmations.Requests[^1].Title, app.Confirmations.Requests[^1].Text);
        var afterCancel = (await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct)).Plans.Count;
        var pendingAfterCancel = await app.OnUi(() => app.Plans.PendingDelete);
        app.Confirmations.Choice = ConfirmationChoice.Confirm;
        await app.OnUi(() => Docs().Actions.DeleteCommand.ExecuteAsync(Docs()));

        Assert.Equal(("Paused", "Paused: no scheduled runs", true), paused);
        Assert.True(pausedInService);
        Assert.Equal(("Active", next, false), resumed);
        Assert.StartsWith("Running, ", running, StringComparison.Ordinal);
        Assert.StartsWith("Succeeded, ", lastResult, StringComparison.Ordinal);
        Assert.Contains(("Backup", "Succeeded", "Docs"), recent);
        Assert.All(recent, r => Assert.Equal("Docs", r.Plan));
        Assert.Equal("The “Docs” plan will be deleted", title);
        Assert.Equal(
            "Its schedule stops and the plan leaves the list. The snapshots it took stay in the repository “laptop” and can be opened from Restore.",
            confirmation);
        Assert.Equal(2, afterCancel);
        Assert.Null(pendingAfterCancel);
        Assert.Equal(["Photos"], await app.OnUi(() => app.Plans.Plans.Select(p => p.Name).ToList()));
        Assert.Equal(["Photos"], (await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct)).Plans.Select(p => p.Definition.Name));
        Assert.Single((await service.SnapshotsClient().ListAsync(new ListSnapshotsRequest { Repository = "laptop" }, cancellationToken: Ct)).Snapshots);
    }

    [Fact]
    public async Task With_no_plans_a_starting_point_from_the_suggested_folders_opens_the_editor_filled_in()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var documents = CreateSource("Documents");
        var pictures = CreateSource("Pictures");
        var emptyMusic = _temp.Combine("Music");
        Directory.CreateDirectory(emptyMusic);
        await using var app = await TestApp.StartAsync(service);
        app.KnownFolders.Folders = [new(documents, false), new(emptyMusic, false), new(pictures, true)];

        await app.OnUi(() => app.Plans.RefreshAsync());
        await app.UntilAsync(() => app.Plans.StartingPoints.Count == 3, "the starting points are listed");
        var empty = await app.OnUi(() => app.Plans.IsEmpty);
        var points = await app.OnUi(() => app.Plans.StartingPoints.Select(p => (p.Title, p.Description)).ToList());

        await app.OnUi(() => app.Plans.StartFromAsync(app.Plans.StartingPoints[0]));
        var editor = await app.OnUi(() => app.Plans.Editor!);
        var filled = await app.OnUi(() => (
            editor.IsNew,
            editor.Name,
            Sources: editor.Sources.Select(s => s.Path).ToList(),
            Repository: editor.SelectedRepository?.Title,
            Triggers: editor.Triggers.Select(t => (t.Kind.Value, t.Time)).ToList(),
            Retention: (editor.KeepLast, editor.KeepHourly, editor.KeepDaily, editor.KeepWeekly, editor.KeepMonthly, editor.KeepYearly)));
        var saved = await app.OnUi(() => app.Plans.SaveEditorAsync());

        Assert.True(empty);
        // The wizard's suggestions: the known folders that hold data. Music is empty, so it is left out.
        Assert.Equal(
            [
                ("Documents", "Every day at 12:00. 14 daily, 8 weekly and 12 monthly snapshots."),
                ("Pictures", "Every day at 12:00. 14 daily, 8 weekly and 12 monthly snapshots."),
                ("A frequently changing folder", "Every hour. 48 hourly and 30 daily snapshots."),
            ],
            points);
        Assert.Equal((true, "Documents", "laptop"), (filled.IsNew, filled.Name, filled.Repository));
        Assert.Equal([documents], filled.Sources);
        Assert.Equal([(TriggerKind.Daily, TimeSpan.FromHours(12))], filled.Triggers);
        Assert.Equal((0d, 0d, 14d, 8d, 12d, 0d), filled.Retention);
        Assert.True(saved);
        var plan = await GetPlanAsync(service, "Documents");
        Assert.Equal([documents], plan.Definition.Sources);
        Assert.False(await app.OnUi(() => app.Plans.IsEmpty));
    }

    [Fact]
    public async Task The_frequently_changing_folder_starting_point_asks_for_the_folder_and_backs_it_up_every_hour()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var projects = CreateSource("Projects");
        await using var app = await TestApp.StartAsync(service);
        await app.OnUi(() => app.Plans.RefreshAsync());
        await app.UntilAsync(() => app.Plans.StartingPoints.Count == 1, "the folder-of-your-choice starting point is listed");

        // Cancelling the folder picker opens nothing.
        await app.OnUi(() => app.Plans.StartFromAsync(app.Plans.StartingPoints[0]));
        var afterCancel = await app.OnUi(() => app.Plans.Editor);
        app.Pickers.NextFolders.Enqueue(projects);
        await app.OnUi(() => app.Plans.StartFromAsync(app.Plans.StartingPoints[0]));
        var editor = await app.OnUi(() => app.Plans.Editor!);
        var filled = await app.OnUi(() => (
            editor.Name,
            Sources: editor.Sources.Select(s => s.Path).ToList(),
            Triggers: editor.Triggers.Select(t => (t.Kind.Value, t.Every, t.Unit.Value)).ToList(),
            Retention: (editor.KeepLast, editor.KeepHourly, editor.KeepDaily, editor.KeepWeekly, editor.KeepMonthly, editor.KeepYearly)));

        Assert.Null(afterCancel);
        Assert.Equal("Projects", filled.Name);
        Assert.Equal([projects], filled.Sources);
        Assert.Equal([(TriggerKind.Interval, 1d, IntervalUnit.Hours)], filled.Triggers);
        Assert.Equal((0d, 48d, 30d, 0d, 0d, 0d), filled.Retention);
    }

    [Fact]
    public async Task The_delete_dialog_names_the_plan_and_keep_plan_leaves_it_in_place()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        await CreatePlanAsync(app, "Docs", CreateSource("Documents"));
        app.Confirmations.Choice = ConfirmationChoice.Cancel;

        await app.OnUi(() => app.Plans.Plans.Single().Actions.DeleteCommand.ExecuteAsync(app.Plans.Plans.Single()));
        var (title, text) = (app.Confirmations.Requests[^1].Title, app.Confirmations.Requests[^1].Text);
        var request = app.Confirmations.Requests[^1];

        Assert.Equal("The “Docs” plan will be deleted", title);
        Assert.Equal("Its schedule stops and the plan leaves the list. The snapshots it took stay in the repository “laptop” and can be opened from Restore.", text);
        Assert.Equal(("Delete plan", "Keep plan", ConfirmationChoice.Cancel), (request.Confirm, request.Cancel, request.Default));
        Assert.Equal(["Docs"], await app.OnUi(() => app.Plans.Plans.Select(p => p.Name).ToList()));
        Assert.Equal(["Docs"], (await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct)).Plans.Select(p => p.Definition.Name));
        Assert.Null(await app.OnUi(() => app.Plans.PendingDelete));
    }

    [Fact]
    public async Task The_side_panel_shows_the_form_over_recent_runs_and_closes_when_both_are_closed()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        await CreatePlanAsync(app, "Docs", CreateSource("Documents"));
        var changes = new List<PlansSidePanel>();
        await app.OnUi(() => app.Plans.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlansViewModel.SidePanel))
            {
                changes.Add(app.Plans.SidePanel);
            }
        });
        var initial = await app.OnUi(() => app.Plans.SidePanel);

        await app.OnUi(() => app.Plans.NewPlanAsync());
        await app.OnUi(() => app.Plans.ShowRecentRunsAsync(app.Plans.Plans.Single()));
        var withBoth = await app.OnUi(() => app.Plans.SidePanel);
        await app.OnUi(() => app.Plans.CloseEditor());
        var afterCancel = await app.OnUi(() => app.Plans.SidePanel);
        await app.OnUi(() => app.Plans.CloseRecentRuns());
        var afterClose = await app.OnUi(() => app.Plans.SidePanel);

        Assert.Equal(PlansSidePanel.None, initial);
        Assert.Equal(PlansSidePanel.Editor, withBoth);
        Assert.Equal(PlansSidePanel.RecentRuns, afterCancel);
        Assert.Equal(PlansSidePanel.None, afterClose);
        Assert.Equal([PlansSidePanel.Editor, PlansSidePanel.RecentRuns, PlansSidePanel.None], changes.Distinct());
    }

    [Fact]
    public async Task Plans_created_paused_run_and_deleted_elsewhere_show_in_the_list_without_a_refresh()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        await app.OnUi(() => app.Plans.RefreshAsync());
        PlanItem? Docs() => app.Plans.Plans.SingleOrDefault(p => p.Name == "Docs");

        await CliAsync(service, "plan", "create", "Docs", CreateSource("Documents"), "--repo", "laptop");
        await app.UntilAsync(() => Docs() is not null, "the new plan shows in the list");
        var created = await app.OnUi(() => (Docs()!.Status, Docs()!.LastResult));
        await CliAsync(service, "plan", "pause", "Docs");
        await app.UntilAsync(() => Docs()!.IsPaused, "the list shows the plan paused");
        await CliAsync(service, "plan", "run", "Docs");
        await app.UntilAsync(() => Docs()!.LastResult.StartsWith("Succeeded, ", StringComparison.Ordinal), "the list shows the run's result");
        await CliAsync(service, "plan", "delete", "Docs");
        await app.UntilAsync(() => Docs() is null, "the deleted plan leaves the list");

        Assert.Equal(("Active", "Never backed up"), created);
    }

    [Fact]
    public async Task A_standard_user_sees_only_their_own_plans()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        await CreatePlanAsync(app, "Mine", CreateSource("Documents"));
        await AddPlanOfAnotherAccountAsync(service, "Theirs");

        await app.OnUi(() => app.Plans.RefreshAsync());

        Assert.False(await app.OnUi(() => app.Plans.ShowsOwners));
        Assert.Equal([("Mine", string.Empty)], await app.OnUi(() => app.Plans.Plans.Select(p => (p.Name, p.Owner)).ToList()));
    }

    [Fact]
    public async Task An_administrator_sees_every_accounts_plans_with_their_owners()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        await CreatePlanAsync(app, "Mine", CreateSource("Documents"));
        await AddPlanOfAnotherAccountAsync(service, "Theirs");

        await app.OnUi(() => app.Plans.RefreshAsync());
        await app.UntilAsync(() => app.Plans.ShowsOwners && app.Plans.Plans.Count == 2 && app.Plans.Plans.All(p => p.Owner.Length > 0), "the list shows every plan's owner");

        Assert.Equal(
            [("Mine", $"Owner: {WindowsIdentity.GetCurrent().Name}"), ("Theirs", $"Owner: {OtherSid}")],
            await app.OnUi(() => app.Plans.Plans.Select(p => (p.Name, p.Owner)).ToList()));
    }

    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private async Task AddPlanOfAnotherAccountAsync(ServiceTestHost service, string name)
    {
        var repository = (await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories[0];
        await using var db = StateDatabase.Open(service.DataDirectory);
        db.Plans.Add(new Service.State.PlanRecord
        {
            Id = Guid.NewGuid(),
            OwnerSid = OtherSid,
            Name = name,
            RepositoryId = Guid.Parse(repository.Id),
            Sources = [CreateSource(name)],
            KeepDaily = 30,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(Ct);
    }

    private static async Task CliAsync(ServiceTestHost service, params string[] args)
    {
        var result = await service.Cli().RunAsync(args);
        Assert.True(result.ExitCode == ExitCode.Success, result.Error);
    }

    private static Task CreatePlanAsync(TestApp app, string name, params string[] sources) => CreatePlanAsync(app, name, _ => { }, sources);

    private static async Task CreatePlanAsync(TestApp app, string name, Action<PlanEditorViewModel> configure, params string[] sources)
    {
        await app.OnUi(() => app.Plans.NewPlanAsync());
        var editor = await app.OnUi(() => app.Plans.Editor!);
        await app.OnUi(() =>
        {
            editor.Name = name;
            foreach (var source in sources)
            {
                editor.AddSource(source);
            }

            configure(editor);
        });
        Assert.True(await app.OnUi(() => app.Plans.SaveEditorAsync()), await app.OnUi(() => editor.ErrorMessage));
    }

    /// <summary>Denies the current account reading <paramref name="folder"/> until disposed.</summary>
    private static Undo DenyRead(string folder)
    {
        var directory = new DirectoryInfo(folder);
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        var security = directory.GetAccessControl();
        security.AddAccessRule(rule);
        directory.SetAccessControl(security);
        return new Undo(() =>
        {
            var restored = directory.GetAccessControl();
            restored.RemoveAccessRule(rule);
            directory.SetAccessControl(restored);
        });
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    private static async Task<PlanInfo> GetPlanAsync(ServiceTestHost service, string plan) =>
        (await service.PlansClient().GetAsync(new GetPlanRequest { Plan = plan }, cancellationToken: Ct)).Plan;

    private string CreateSource(string name)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        return source;
    }
}
