using System.Security.Principal;

using Google.Protobuf.WellKnownTypes;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Contracts;
using ShadowBackup.Service.State;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// Run history as Activity reads it: <c>Runs.List</c> filters and cursor paging, <c>Runs.Get</c> warning paging and
/// text filter. History is planted in the state database (as earlier runs, or another account's, left it).
/// </summary>
public sealed class RunHistoryTests
{
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private static readonly DateTimeOffset Monday = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    private static readonly Guid LaptopId = Guid.NewGuid();

    private static readonly Guid NasId = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Me => WindowsIdentity.GetCurrent().User!.Value;

    [Fact]
    public async Task Filtering_by_plan_lists_only_that_plans_runs_by_its_name_or_id()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var documents = Guid.NewGuid();
        await PlantAsync(service,
            Run(Monday, plan: (documents, "Documents")),
            Run(Monday.AddHours(1), plan: (Guid.NewGuid(), "Photos")),
            Run(Monday.AddHours(2)),
            Run(Monday.AddHours(3), plan: (documents, "Documents")));

        var byName = await ListAsync(service, new ListRunsRequest { Plan = "Documents" });
        var byId = await ListAsync(service, new ListRunsRequest { Plan = documents.ToString() });

        Assert.Equal([Monday.AddHours(3), Monday], byName.Runs.Select(StartedAt));
        Assert.Equal([Monday.AddHours(3), Monday], byId.Runs.Select(StartedAt));
    }

    [Fact]
    public async Task Filtering_by_repository_lists_only_the_runs_into_it_by_its_name_or_id()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await PlantAsync(service, Run(Monday, nas: true), Run(Monday.AddHours(1)), Run(Monday.AddHours(2), nas: true));

        var byName = await ListAsync(service, new ListRunsRequest { Repository = "nas" });
        var byId = await ListAsync(service, new ListRunsRequest { Repository = NasId.ToString() });

        Assert.Equal([Monday.AddHours(2), Monday], byName.Runs.Select(StartedAt));
        Assert.Equal([Monday.AddHours(2), Monday], byId.Runs.Select(StartedAt));
    }

    [Fact]
    public async Task Filtering_by_kinds_lists_only_runs_of_those_kinds()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await PlantAsync(service,
            Run(Monday, kind: RunKindValue.Backup),
            Run(Monday.AddHours(1), kind: RunKindValue.Prune, trigger: "schedule"),
            Run(Monday.AddHours(2), kind: RunKindValue.Forget, trigger: "retention"),
            Run(Monday.AddHours(3), kind: RunKindValue.Restore));

        var maintenance = await ListAsync(service, new ListRunsRequest { Kinds = { RunKind.Prune, RunKind.Forget } });

        Assert.Equal([RunKind.Forget, RunKind.Prune], maintenance.Runs.Select(r => r.Kind));
    }

    [Fact]
    public async Task Filtering_by_outcomes_lists_only_runs_that_ended_so_or_are_running()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await PlantAsync(service,
            Run(Monday, status: RunStatusValue.Failed),
            Run(Monday.AddHours(1), status: RunStatusValue.Succeeded),
            Run(Monday.AddHours(2), status: RunStatusValue.Skipped, trigger: "schedule"),
            Run(Monday.AddHours(3), status: RunStatusValue.Interrupted));

        var problems = await ListAsync(service, new ListRunsRequest { Outcomes = { RunStatus.Failed, RunStatus.Interrupted } });

        Assert.Equal([RunStatus.Interrupted, RunStatus.Failed], problems.Runs.Select(r => r.Status));
    }

    [Fact]
    public async Task Filtering_by_time_lists_runs_that_started_from_the_lower_bound_up_to_but_not_at_the_upper()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await PlantAsync(service, Run(Monday), Run(Monday.AddDays(1)), Run(Monday.AddDays(2)), Run(Monday.AddDays(3)));

        var tuesdayAndWednesday = await ListAsync(service, new ListRunsRequest
        {
            From = Timestamp.FromDateTimeOffset(Monday.AddDays(1)),
            To = Timestamp.FromDateTimeOffset(Monday.AddDays(3)),
        });
        var fromWednesday = await ListAsync(service, new ListRunsRequest { From = Timestamp.FromDateTimeOffset(Monday.AddDays(2)) });

        Assert.Equal([Monday.AddDays(2), Monday.AddDays(1)], tuesdayAndWednesday.Runs.Select(StartedAt));
        Assert.Equal([Monday.AddDays(3), Monday.AddDays(2)], fromWednesday.Runs.Select(StartedAt));
    }

    [Fact]
    public async Task Paging_walks_the_whole_history_once_even_while_new_runs_start_and_when_runs_share_a_start_time()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var history = Enumerable.Range(0, 7).Select(i => Run(Monday.AddHours(i / 2))).ToArray();
        await PlantAsync(service, history);

        var first = await ListAsync(service, new ListRunsRequest { Limit = 3 });
        await PlantAsync(service, Run(Monday.AddDays(1)), Run(Monday.AddDays(2)));
        var second = await ListAsync(service, new ListRunsRequest { Limit = 3, PageToken = first.NextPageToken });
        var third = await ListAsync(service, new ListRunsRequest { Limit = 3, PageToken = second.NextPageToken });

        var walked = first.Runs.Concat(second.Runs).Concat(third.Runs).ToList();
        Assert.Equal(history.Select(r => r.Id.ToString("D")).Order(), walked.Select(r => r.Id).Order());
        Assert.Equal(walked.Select(StartedAt).OrderDescending(), walked.Select(StartedAt));
        Assert.Equal([3, 3, 1], new[] { first, second, third }.Select(page => page.Runs.Count));
        Assert.NotEmpty(second.NextPageToken);
        Assert.Empty(third.NextPageToken);
    }

    [Fact]
    public async Task Paging_keeps_the_filters()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await PlantAsync(service, Enumerable.Range(0, 6).Select(i => Run(Monday.AddHours(i), nas: i % 2 == 0)).ToArray());

        var first = await ListAsync(service, new ListRunsRequest { Repository = "nas", Limit = 2 });
        var second = await ListAsync(service, new ListRunsRequest { Repository = "nas", Limit = 2, PageToken = first.NextPageToken });

        Assert.Equal([Monday.AddHours(4), Monday.AddHours(2), Monday], first.Runs.Concat(second.Runs).Select(StartedAt));
        Assert.Empty(second.NextPageToken);
    }

    [Fact]
    public async Task A_page_token_that_is_not_one_the_service_gave_is_refused()
    {
        await using var service = await ServiceTestHost.StartAsync();

        var error = await Assert.ThrowsAsync<Grpc.Core.RpcException>(() => ListAsync(service, new ListRunsRequest { PageToken = "nonsense" }));

        Assert.Equal(Grpc.Core.StatusCode.InvalidArgument, error.StatusCode);
    }

    [Fact]
    public async Task Filtered_pages_hold_only_the_callers_own_runs_for_a_standard_user_and_everyones_for_an_administrator()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await PlantAsync(service,
            Run(Monday, nas: true),
            Run(Monday.AddHours(1), nas: true, owner: OtherSid),
            Run(Monday.AddHours(2), nas: true, owner: OtherSid),
            Run(Monday.AddHours(3), nas: true));

        var first = await ListAsync(service, new ListRunsRequest { Repository = "nas", Limit = 1 });
        var rest = await ListAsync(service, new ListRunsRequest { Repository = "nas", PageToken = first.NextPageToken });
        var owners = first.Runs.Concat(rest.Runs).Select(r => r.OwnerSid).ToList();

        Assert.Equal(Elevation.IsElevated ? [Me, OtherSid, OtherSid, Me] : [Me, Me], owners);
    }

    [Fact]
    public async Task A_standard_user_cannot_read_another_accounts_run_or_its_warnings()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync();
        var theirs = Run(Monday, owner: OtherSid);
        await PlantAsync(service, theirs);

        var error = await Assert.ThrowsAsync<Grpc.Core.RpcException>(() => service.RunsClient().GetAsync(
            new GetRunRequest { RunId = theirs.Id.ToString(), WarningLimit = 10 }, cancellationToken: Ct).ResponseAsync);

        Assert.Equal(Grpc.Core.StatusCode.PermissionDenied, error.StatusCode);
    }

    [Fact]
    public async Task Warnings_come_a_page_at_a_time_in_the_order_they_were_recorded()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var run = Run(Monday, status: RunStatusValue.CompletedWithWarnings);
        await PlantAsync(service, run);
        await PlantWarningsAsync(service, run.Id, Enumerable.Range(1, 5).Select(i => ($@"C:\Data\file{i}.txt", "Skipped: in use")).ToArray());

        var pages = new List<GetRunReply>();
        var token = string.Empty;
        do
        {
            var page = await GetAsync(service, new GetRunRequest { RunId = run.Id.ToString(), WarningLimit = 2, WarningPageToken = token });
            pages.Add(page);
            token = page.NextWarningPageToken;
        }
        while (token.Length > 0);

        Assert.Equal([2, 2, 1], pages.Select(p => p.Warnings.Count));
        Assert.Equal(Enumerable.Range(1, 5).Select(i => $@"C:\Data\file{i}.txt"), pages.SelectMany(p => p.Warnings).Select(w => w.Path));
        Assert.All(pages, p => Assert.Equal(run.Id.ToString(), p.Run.Id));
    }

    [Fact]
    public async Task Without_a_warning_limit_every_warning_comes_at_once()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var run = Run(Monday, status: RunStatusValue.CompletedWithWarnings);
        await PlantAsync(service, run);
        await PlantWarningsAsync(service, run.Id, Enumerable.Range(1, 300).Select(i => ($"f{i}", "Skipped")).ToArray());

        var reply = await GetAsync(service, new GetRunRequest { RunId = run.Id.ToString() });

        Assert.Equal(300, reply.Warnings.Count);
        Assert.Empty(reply.NextWarningPageToken);
    }

    [Fact]
    public async Task The_warning_filter_keeps_warnings_whose_path_or_message_contains_the_text_ignoring_case_across_pages()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var run = Run(Monday, status: RunStatusValue.CompletedWithWarnings);
        await PlantAsync(service, run);
        await PlantWarningsAsync(service, run.Id,
            (@"C:\Photos\a.jpg", "Skipped: in use"),
            (@"C:\Data\b.txt", "Skipped: access denied"),
            (@"C:\PHOTOS\c.jpg", "Skipped: access denied"),
            (@"C:\Data\d.txt", "Skipped: in use"),
            (string.Empty, "The photos folder was renamed during the backup"));

        var first = await GetAsync(service, new GetRunRequest { RunId = run.Id.ToString(), WarningFilter = "photos", WarningLimit = 2 });
        var second = await GetAsync(service, new GetRunRequest
        {
            RunId = run.Id.ToString(),
            WarningFilter = "photos",
            WarningLimit = 2,
            WarningPageToken = first.NextWarningPageToken,
        });
        var denied = await GetAsync(service, new GetRunRequest { RunId = run.Id.ToString(), WarningFilter = "ACCESS DENIED" });

        Assert.Equal([@"C:\Photos\a.jpg", @"C:\PHOTOS\c.jpg", string.Empty], first.Warnings.Concat(second.Warnings).Select(w => w.Path));
        Assert.Empty(second.NextWarningPageToken);
        Assert.Equal([@"C:\Data\b.txt", @"C:\PHOTOS\c.jpg"], denied.Warnings.Select(w => w.Path));
    }

    [Fact]
    public async Task The_runs_command_filters_by_plan_repository_kind_status_and_time()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var documents = (Guid.NewGuid(), "Documents");
        var wanted = new[]
        {
            Run(Monday.AddHours(1), plan: documents, nas: true, status: RunStatusValue.Failed),
            Run(Monday.AddHours(2), plan: documents, nas: true, kind: RunKindValue.Forget, status: RunStatusValue.Interrupted, trigger: "retention"),
        };
        await PlantAsync(service,
        [
            .. wanted,
            Run(Monday.AddHours(3), plan: documents, nas: true, kind: RunKindValue.Forget, status: RunStatusValue.Interrupted, trigger: "retention"),
            Run(Monday, plan: documents, nas: true, status: RunStatusValue.Failed),
            Run(Monday.AddHours(1), plan: documents, status: RunStatusValue.Failed),
            Run(Monday.AddHours(1), nas: true, status: RunStatusValue.Failed),
            Run(Monday.AddHours(1), plan: documents, nas: true, status: RunStatusValue.Succeeded),
            Run(Monday.AddHours(1), plan: documents, nas: true, kind: RunKindValue.Prune, status: RunStatusValue.Failed),
        ]);

        var result = await service.Cli().RunAsync(
            "runs", "--json", "--plan", "Documents", "--repo", "nas", "--kind", "backup", "--kind", "forget",
            "--status", "failed", "--status", "interrupted", "--from", "2026-11-30T09:30:00Z", "--to", "2026-11-30T12:00:00Z");
        var badKind = await service.Cli().RunAsync("runs", "--kind", "photocopy");

        Assert.True(result.ExitCode == ExitCode.Success, result.Error);
        var ids = System.Text.Json.JsonDocument.Parse(result.Output).RootElement.EnumerateArray().Select(r => r.GetProperty("id").GetString());
        Assert.Equal(wanted.Reverse().Select(r => r.Id.ToString("D")), ids);
        Assert.Equal(ExitCode.UsageError, badKind.ExitCode);
        Assert.Contains("photocopy", badKind.Error, StringComparison.Ordinal);
    }

    private static async Task<GetRunReply> GetAsync(ServiceTestHost service, GetRunRequest request) =>
        await service.RunsClient().GetAsync(request, cancellationToken: Ct);

    private static async Task PlantWarningsAsync(ServiceTestHost service, Guid runId, params (string Path, string Message)[] warnings)
    {
        await using var db = StateDatabase.Open(service.DataDirectory);
        db.RunWarnings.AddRange(warnings.Select((w, i) => new RunWarningRecord
        {
            RunId = runId,
            Sequence = i + 1,
            Path = w.Path.Length == 0 ? null : w.Path,
            Message = w.Message,
        }));
        var run = await db.Runs.SingleAsync(r => r.Id == runId, Ct);
        run.WarningCount = warnings.Length;
        await db.SaveChangesAsync(Ct);
    }

    private static DateTimeOffset StartedAt(RunInfo run) => run.StartedAt.ToDateTimeOffset();

    private static async Task<ListRunsReply> ListAsync(ServiceTestHost service, ListRunsRequest request) =>
        await service.RunsClient().ListAsync(request, cancellationToken: Ct);

    private static RunRecord Run(
        DateTimeOffset startedAt,
        (Guid Id, string Name)? plan = null,
        bool nas = false,
        RunKindValue kind = RunKindValue.Backup,
        RunStatusValue status = RunStatusValue.Succeeded,
        string trigger = "manual",
        string? owner = null) => new()
        {
            Id = Guid.NewGuid(),
            Kind = kind,
            Status = status,
            Trigger = trigger,
            OwnerSid = owner ?? Me,
            RepositoryId = nas ? NasId : LaptopId,
            RepositoryName = nas ? "nas" : "laptop",
            PlanId = plan?.Id,
            PlanName = plan?.Name,
            StartedAt = startedAt,
            EndedAt = status == RunStatusValue.Running ? null : startedAt.AddMinutes(5),
        };

    private static async Task PlantAsync(ServiceTestHost service, params RunRecord[] runs)
    {
        await using var db = StateDatabase.Open(service.DataDirectory);
        db.Runs.AddRange(runs);
        await db.SaveChangesAsync(Ct);
    }
}
