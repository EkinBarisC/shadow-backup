using System.Security.Principal;

using Google.Protobuf.WellKnownTypes;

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
