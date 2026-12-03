using System.Security.AccessControl;
using System.Security.Principal;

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
        Assert.Equal(new PlanConditions { NotOnBattery = true }, plan.Definition.Conditions);
        Assert.Equal(new Contracts.RetentionPolicy { KeepLast = 0, KeepHourly = 24, KeepDaily = 14, KeepWeekly = 12 }, plan.Definition.Retention);
        Assert.True(plan.Definition.IncludeCloudOnlyFiles);

        var row = await app.OnUi(() => Assert.Single(app.Plans.Plans));
        Assert.Equal(("Docs", "laptop", "Active", "Never backed up", string.Empty), (row.Name, row.Repository, row.Status, row.LastResult, row.Owner));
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
