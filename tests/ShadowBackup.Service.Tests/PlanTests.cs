using System.Security.Principal;
using System.Text.Json;

using Grpc.Core;

using ShadowBackup.Contracts;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// Plans live in the service: CLI <c>plan create</c>, <c>list</c>, <c>show</c>, <c>edit</c>, <c>pause</c>,
/// <c>resume</c>, <c>delete</c> and <c>run</c>, owner filtering, source checks at save, and persistence.
/// </summary>
public sealed class PlanTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string CurrentSid => WindowsIdentity.GetCurrent().User!.Value;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Plan_create_saves_a_plan_with_the_default_GFS_retention_and_plan_list_shows_it()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);

        var created = await service.Cli().RunAsync(
            "plan", "create", "Docs", source, "--repo", "laptop", "--exclude", "**/*.tmp", "--every", "2h", "--daily", "21:30",
            "--weekly", "mon,fri@08:15", "--on-drive-connect", "--not-on-battery");
        var table = await service.Cli().RunAsync("plan", "list");
        var json = await service.Cli().RunAsync("plan", "list", "--json");

        Assert.Equal(ExitCode.Success, created.ExitCode);
        Assert.Matches(@"Created plan Docs \([0-9a-f]{8}\)", created.Output);
        Assert.Equal(ExitCode.Success, table.ExitCode);
        Assert.Matches(@"(?m)^Name +ID +Repository +Status +Next run +Last success +Sources\r?$", table.Output);
        Assert.Matches(@"(?m)^Docs +[0-9a-f]{8} +laptop +active +\d{4}-\d\d-\d\d \d\d:\d\d +never +" + System.Text.RegularExpressions.Regex.Escape(source) + @"\r?$", table.Output);
        Assert.Contains("1 plan", table.Output, StringComparison.Ordinal);

        var plan = Assert.Single(JsonDocument.Parse(json.Output).RootElement.EnumerateArray().ToList());
        Assert.Equal(
            ["id", "name", "ownerSid", "repository", "sources", "excludes", "triggers", "conditions", "retention", "includeCloudOnlyFiles", "paused", "createdAt", "nextRunAt", "waitingForConditions", "waitingReason", "lastSucceededAt", "lastRun"],
            plan.EnumerateObject().Select(p => p.Name));
        Assert.Equal("Docs", plan.GetProperty("name").GetString());
        Assert.Equal(CurrentSid, plan.GetProperty("ownerSid").GetString());
        Assert.Equal("laptop", plan.GetProperty("repository").GetProperty("name").GetString());
        Assert.Equal([source], plan.GetProperty("sources").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(["**/*.tmp"], plan.GetProperty("excludes").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(
            """[{"kind":"interval","everyMinutes":120},{"kind":"daily","time":"21:30"},{"kind":"weekly","days":["monday","friday"],"time":"08:15"},{"kind":"driveConnect"}]""",
            Compact(plan.GetProperty("triggers")));
        Assert.Equal("""{"notOnBattery":true,"notOnMeteredConnection":false,"waitForIdle":false,"idleMinutes":10,"idleMaxWaitMinutes":240}""", Compact(plan.GetProperty("conditions")));
        Assert.Equal(
            """{"keepLast":0,"keepHourly":24,"keepDaily":30,"keepWeekly":12,"keepMonthly":60,"keepYearly":null}""",
            Compact(plan.GetProperty("retention")));
        Assert.False(plan.GetProperty("paused").GetBoolean());
    }

    [Fact]
    public async Task Saving_a_plan_rejects_sources_the_standard_user_cannot_read_naming_each_one()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var readable = CreateSource("Documents");
        var secret = CreateSource("Secret");
        var alsoSecret = CreateSource("Payroll");
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        using var denySecret = DenyRead(secret);
        using var denyAlsoSecret = DenyRead(alsoSecret);

        var result = await service.Cli().RunAsync("plan", "create", "Docs", readable, secret, alsoSecret, "--repo", "laptop");
        var list = await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct);

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("The plan was not saved. Your account cannot read", result.Error, StringComparison.Ordinal);
        Assert.Contains($"'{secret}'", result.Error, StringComparison.Ordinal);
        Assert.Contains($"'{alsoSecret}'", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain($"'{readable}'", result.Error, StringComparison.Ordinal);
        Assert.Empty(list.Plans);
    }

    [Fact]
    public async Task Editing_a_plan_checks_added_sources_as_saving_does()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var readable = CreateSource("Documents");
        var secret = CreateSource("Secret");
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs", readable);
        using var deny = DenyRead(secret);

        var result = await service.Cli().RunAsync("plan", "edit", "Docs", "--add-source", secret);

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains($"Your account cannot read '{secret}'", result.Error, StringComparison.Ordinal);
        Assert.Equal([readable], (await GetPlanAsync(service, "Docs")).Definition.Sources);
    }

    [Fact]
    public async Task Saving_a_plan_rejects_sources_that_do_not_exist_and_relative_ones()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var missing = _temp.Combine("Nowhere");
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);

        var result = await service.Cli().RunAsync("plan", "create", "Docs", CreateSource("Documents"), missing, "--repo", "laptop");
        var relative = await Assert.ThrowsAsync<RpcException>(async () => await service.PlansClient().CreateAsync(
            new CreatePlanRequest { Definition = new PlanDefinition { Name = "Docs", Repository = "laptop", Sources = { "Documents" } } }, cancellationToken: Ct));

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains($"No folder or file exists at '{missing}'", result.Error, StringComparison.Ordinal);
        Assert.Equal(StatusCode.InvalidArgument, relative.StatusCode);
        Assert.Empty((await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct)).Plans);
    }

    [Fact]
    public async Task Saving_a_plan_refuses_an_unknown_repository_a_taken_name_and_a_retention_that_keeps_nothing()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs", source);

        var unknown = await service.Cli().RunAsync("plan", "create", "Other", source, "--repo", "nowhere");
        var taken = await service.Cli().RunAsync("plan", "create", "docs", source, "--repo", "laptop");
        var keepsNothing = await service.Cli().RunAsync(
            "plan", "create", "Other", source, "--repo", "laptop",
            "--keep-last", "0", "--keep-hourly", "0", "--keep-daily", "0", "--keep-weekly", "0", "--keep-monthly", "0", "--keep-yearly", "0");
        var path = await service.Cli().RunAsync("plan", "create", "Other", source, "--repo", _temp.Combine("repo"));

        Assert.Contains("No repository named 'nowhere' is registered", unknown.Error, StringComparison.Ordinal);
        Assert.Contains("A plan named 'docs' already exists", taken.Error, StringComparison.Ordinal);
        Assert.Contains("must keep at least one snapshot", keepsNothing.Error, StringComparison.Ordinal);
        Assert.Equal(ExitCode.UsageError, path.ExitCode);
        Assert.Contains("must name a repository registered with the service", path.Error, StringComparison.Ordinal);
        Assert.Single((await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct)).Plans);
    }

    [Fact]
    public async Task Plan_run_backs_up_the_plan_recording_it_in_the_snapshot_with_the_previous_one_as_its_parent()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        File.WriteAllText(Path.Combine(source, "skip.tmp"), "excluded");
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        // Keeping every snapshot: with the default policy, the forget after the second backup would remove the first (same hour).
        var plan = await CreatePlanAsync(service, "Docs", source, "--exclude", "*.tmp", "--keep-last", "all");

        var first = await service.Cli().RunAsync("plan", "run", "Docs");
        File.WriteAllText(Path.Combine(source, "new.txt"), "gamma");
        var second = await service.Cli().RunAsync("plan", "run", plan.Id[..8]);

        Assert.Equal(ExitCode.Success, first.ExitCode);
        Assert.Matches(@"Snapshot [0-9a-f]{64} saved", first.Output);
        Assert.Equal(ExitCode.Success, second.ExitCode);
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        var snapshots = (await repository.ListSnapshotsAsync(cancellationToken: Ct)).OrderBy(s => s.Time).ToList();
        Assert.Equal(2, snapshots.Count);
        Assert.All(snapshots, snapshot =>
        {
            Assert.Equal(new SnapshotPlan(Guid.Parse(plan.Id), "Docs"), snapshot.Plan);
            Assert.Equal(Environment.MachineName, snapshot.Host, ignoreCase: true);
            Assert.Equal(CurrentSid, snapshot.OwnerSid);
            Assert.Equal([source], snapshot.Paths);
        });
        Assert.Null(snapshots[0].Parent);
        Assert.Equal(snapshots[0].Id, snapshots[1].Parent);
        Assert.Equal(2, snapshots[0].Summary.Files);

        var runs = (await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs.Where(r => r.Kind == RunKind.Backup).ToList();
        Assert.Equal(2, runs.Count);
        Assert.All(runs, run =>
        {
            Assert.Equal("Docs", run.PlanName);
            Assert.Equal(plan.Id, run.PlanId);
            Assert.Equal("manual", run.Trigger);
        });
    }

    [Fact]
    public async Task Backup_with_plan_into_a_registered_repository_records_the_saved_plan()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        var plan = await CreatePlanAsync(service, "Docs", source);

        var saved = await service.Cli().RunAsync("backup", source, "--repo", "laptop", "--plan", "docs");
        var unknown = await service.Cli().RunAsync("backup", source, "--repo", "laptop", "--plan", "Elsewhere");

        Assert.Equal(ExitCode.Success, saved.ExitCode);
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        Assert.Equal(new SnapshotPlan(Guid.Parse(plan.Id), "Docs"), Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct)).Plan);
        Assert.Equal(ExitCode.Failure, unknown.ExitCode);
        Assert.Contains("No plan 'Elsewhere' is saved in the service", unknown.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deleting_a_plan_leaves_its_snapshots_in_the_repository()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        var plan = await CreatePlanAsync(service, "Docs", source);
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "run", "Docs")).ExitCode);

        var deleted = await service.Cli().RunAsync("plan", "delete", "Docs");
        var show = await service.Cli().RunAsync("plan", "show", "Docs");

        Assert.Equal(ExitCode.Success, deleted.ExitCode);
        Assert.Contains("Deleted plan Docs. Its snapshots are still in repository laptop.", deleted.Output, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Failure, show.ExitCode);
        Assert.Contains("No plan 'Docs' is saved in the service", show.Error, StringComparison.Ordinal);
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        Assert.Equal(Guid.Parse(plan.Id), Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct)).Plan!.Id);
        Assert.Single((await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs, r => r.Kind == RunKind.Backup);
    }

    [Fact]
    public async Task Plan_show_edit_pause_and_resume_change_the_plan_and_it_persists_across_a_service_restart()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var documents = CreateSource("Documents");
        var pictures = CreateSource("Pictures");
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await service.RegisterRepositoryAsync(_temp.Combine("nas"), "nas", Password);
        await CreatePlanAsync(service, "Docs", documents, "--every", "30m", "--not-on-battery", "--exclude", "*.tmp");

        var edited = await service.Cli().RunAsync(
            "plan", "edit", "Docs", "--name", "Files", "--repo", "nas", "--add-source", pictures, "--remove-source", documents,
            "--remove-exclude", "*.tmp", "--exclude", "*.bak", "--daily", "02:00", "--not-on-battery", "false", "--keep-daily", "7", "--keep-yearly", "3",
            "--include-cloud-only-files");
        var paused = await service.Cli().RunAsync("plan", "pause", "Files");
        await service.RestartAsync();
        var show = await service.Cli().RunAsync("plan", "show", "Files");
        var json = JsonDocument.Parse((await service.Cli().RunAsync("plan", "show", "Files", "--json")).Output).RootElement;
        var resumed = await service.Cli().RunAsync("plan", "resume", "Files");

        Assert.Equal(ExitCode.Success, edited.ExitCode);
        Assert.Matches(@"Saved plan Files \([0-9a-f]{8}\)\.", edited.Output);
        Assert.Contains("Paused plan Files", paused.Output, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, show.ExitCode);
        Assert.Contains("Status:      paused", show.Output, StringComparison.Ordinal);
        Assert.Contains("Repository:  nas", show.Output, StringComparison.Ordinal);
        Assert.Contains($"Sources:     {pictures}", show.Output, StringComparison.Ordinal);
        Assert.Contains("Excludes:    *.bak", show.Output, StringComparison.Ordinal);
        Assert.Contains("Triggers:    daily at 02:00", show.Output, StringComparison.Ordinal);
        Assert.Contains("Conditions:  none", show.Output, StringComparison.Ordinal);
        Assert.Contains("Retention:   last 0, hourly 24, daily 7, weekly 12, monthly 60, yearly 3", show.Output, StringComparison.Ordinal);
        Assert.Contains("Cloud files: backed up (downloaded)", show.Output, StringComparison.Ordinal);
        Assert.True(json.GetProperty("paused").GetBoolean());
        Assert.True(json.GetProperty("includeCloudOnlyFiles").GetBoolean());
        Assert.Equal("Resumed plan Files.", resumed.Output.Trim());
        Assert.False((await GetPlanAsync(service, "Files")).Paused);
    }

    [Fact]
    public async Task Plan_list_and_plan_show_give_the_last_run_and_the_last_success()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var repository = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(repository, "laptop", Password);
        var source = CreateSource("Documents");
        await CreatePlanAsync(service, "Docs", source);
        var never = await service.Cli().RunAsync("plan", "show", "Docs");
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "run", "Docs")).ExitCode);
        var succeeded = await GetPlanAsync(service, "Docs");
        Directory.Delete(source, recursive: true);
        Assert.Equal(ExitCode.Failure, (await service.Cli().RunAsync("plan", "run", "Docs")).ExitCode);

        var table = await service.Cli().RunAsync("plan", "list");
        var show = await service.Cli().RunAsync("plan", "show", "Docs");
        var json = JsonDocument.Parse((await service.Cli().RunAsync("plan", "show", "Docs", "--json")).Output).RootElement;

        var lastSuccess = succeeded.LastSucceededAt.ToDateTimeOffset();
        var local = lastSuccess.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("Last run:    -", never.Output, StringComparison.Ordinal);
        Assert.Contains("Last success: never", never.Output, StringComparison.Ordinal);
        Assert.Matches(@"(?m)^Name +ID +Repository +Status +Next run +Last success +Sources\r?$", table.Output);
        Assert.Matches($@"(?m)^Docs +[0-9a-f]{{8}} +laptop +active +- +{local} +", table.Output);
        Assert.Matches(@"(?m)^Last run:    \d{4}-\d\d-\d\d \d\d:\d\d, failed: .+\r?$", show.Output);
        Assert.Contains($"Last success: {local}", show.Output, StringComparison.Ordinal);
        Assert.Equal(lastSuccess, json.GetProperty("lastSucceededAt").GetDateTimeOffset());
        var lastRun = json.GetProperty("lastRun");
        Assert.Equal("failed", lastRun.GetProperty("status").GetString());
        Assert.NotEqual(succeeded.LastRun.Id, lastRun.GetProperty("id").GetString());
        Assert.NotEmpty(lastRun.GetProperty("error").GetString()!);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("waitingReason").ValueKind);
    }

    [Fact]
    public async Task A_standard_user_sees_and_manages_only_their_own_plans()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Mine", CreateSource("Documents"));
        var theirs = await AddPlanOfAnotherAccountAsync(service, "Theirs");

        var list = await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct);
        var byName = await service.Cli().RunAsync("plan", "show", "Theirs");
        var byId = await service.Cli().RunAsync("plan", "delete", theirs.ToString());
        var run = await service.Cli().RunAsync("plan", "run", theirs.ToString());

        Assert.Equal(["Mine"], list.Plans.Select(p => p.Definition.Name));
        Assert.Contains("No plan 'Theirs' is saved in the service", byName.Error, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Failure, byId.ExitCode);
        Assert.Contains("Permission denied: plan 'Theirs' belongs to another account", byId.Error, StringComparison.Ordinal);
        Assert.Contains("Permission denied", run.Error, StringComparison.Ordinal);
        await using var db = StateDatabase.Open(service.DataDirectory);
        Assert.Equal(2, db.Plans.Count());

        // The refusal carries its code, so the app says it in its user's language.
        var refused = await Assert.ThrowsAsync<RpcException>(async () =>
            await service.PlansClient().DeleteAsync(new DeletePlanRequest { Plan = theirs.ToString() }, cancellationToken: Ct));
        var detail = ErrorDetailTrailer.Of(refused);
        Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
        Assert.Equal(ServiceMessageCodes.PlanOwnedByAnotherAccount, detail?.Code);
        Assert.Equal(["Theirs"], detail!.Args);
    }

    [Fact]
    public async Task Saving_a_plan_refuses_an_idle_time_over_a_day_and_a_wait_for_idle_over_a_week()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = CreateSource("Documents");

        async Task<FieldViolation> RefusedAsync(PlanConditions conditions)
        {
            var refused = await Assert.ThrowsAsync<RpcException>(async () => await service.PlansClient().CreateAsync(
                new CreatePlanRequest { Definition = new PlanDefinition { Name = "Docs", Repository = "laptop", Sources = { source }, Conditions = conditions } },
                cancellationToken: Ct));
            Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
            return Assert.Single(FieldViolationTrailer.Of(refused));
        }

        var idle = await RefusedAsync(new PlanConditions { WaitForIdle = true, IdleMinutes = 25 * 60 });
        var wait = await RefusedAsync(new PlanConditions { WaitForIdle = true, IdleMaxWaitMinutes = 8 * 24 * 60 });

        Assert.Equal((ServiceMessageCodes.IdleTimeTooLong, "24"), (idle.Code, Assert.Single(idle.Args)));
        Assert.Equal((ServiceMessageCodes.IdleWaitTooLong, "7"), (wait.Code, Assert.Single(wait.Args)));
    }

    [Fact]
    public async Task An_administrator_sees_and_manages_every_accounts_plans()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Mine", CreateSource("Documents"));
        var theirs = await AddPlanOfAnotherAccountAsync(service, "Theirs");

        var list = await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct);
        var paused = await service.Cli().RunAsync("plan", "pause", "Theirs");

        Assert.Equal(["Mine", "Theirs"], list.Plans.Select(p => p.Definition.Name));
        Assert.Equal(ExitCode.Success, paused.ExitCode);
        var plan = await GetPlanAsync(service, theirs.ToString());
        Assert.True(plan.Paused);
        Assert.Equal(OtherSid, plan.OwnerSid);
    }

    private static async Task<PlanInfo> CreatePlanAsync(ServiceTestHost service, string name, string source, params string[] options)
    {
        var created = await service.Cli().RunAsync(["plan", "create", name, source, "--repo", "laptop", .. options]);
        Assert.True(created.ExitCode == ExitCode.Success, created.Error);
        return await GetPlanAsync(service, name);
    }

    private static async Task<PlanInfo> GetPlanAsync(ServiceTestHost service, string plan) =>
        (await service.PlansClient().GetAsync(new GetPlanRequest { Plan = plan }, cancellationToken: Ct)).Plan;

    private async Task<Guid> AddPlanOfAnotherAccountAsync(ServiceTestHost service, string name)
    {
        var repository = (await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories[0];
        var id = Guid.NewGuid();
        await using var db = StateDatabase.Open(service.DataDirectory);
        db.Plans.Add(new State.PlanRecord
        {
            Id = id,
            OwnerSid = OtherSid,
            Name = name,
            RepositoryId = Guid.Parse(repository.Id),
            Sources = [CreateSource(name)],
            KeepDaily = 30,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    /// <summary>Denies the current account reading <paramref name="folder"/> until disposed (its owner may still change the ACL).</summary>
    private static AclChange DenyRead(string folder)
    {
        var directory = new DirectoryInfo(folder);
        var rule = new System.Security.AccessControl.FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ReadData,
            System.Security.AccessControl.AccessControlType.Deny);
        var security = directory.GetAccessControl();
        security.AddAccessRule(rule);
        directory.SetAccessControl(security);
        return new AclChange(() =>
        {
            var restored = directory.GetAccessControl();
            restored.RemoveAccessRule(rule);
            directory.SetAccessControl(restored);
        });
    }

    private sealed class AclChange(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    [Fact]
    public async Task A_plan_resumed_while_a_scheduler_pass_reads_it_paused_keeps_its_next_run()
    {
        // Each pause and resume wakes the scheduler, so its passes overlap the next pause or resume. A pass that read the
        // plan as paused must not then save "no next run" over the resume's schedule.
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "create", "Docs", CreateSource("Documents"), "--repo", "laptop", "--daily", "21:30")).ExitCode);
        var client = service.PlansClient();

        var lost = 0;
        for (var i = 0; i < 100; i++)
        {
            await client.PauseAsync(new PausePlanRequest { Plan = "Docs" }, cancellationToken: Ct);
            await client.ResumeAsync(new ResumePlanRequest { Plan = "Docs" }, cancellationToken: Ct);
            if ((await client.GetAsync(new GetPlanRequest { Plan = "Docs" }, cancellationToken: Ct)).Plan.NextRunAt is null)
            {
                lost++;
            }
        }

        Assert.Equal(0, lost);
    }

    private string CreateSource(string name)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "beta");
        return source;
    }

    private static string Compact(JsonElement element) => JsonSerializer.Serialize(element);
}
