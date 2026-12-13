using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Google.Protobuf.WellKnownTypes;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>Whether the user's data is protected, at a glance.</summary>
public enum ProtectionStatus
{
    /// <summary>Every plan has a backup and nothing needs attention.</summary>
    Protected,

    /// <summary>Every plan has a backup, but something needs the user (a failed run, a forgotten key).</summary>
    NeedsAttention,

    /// <summary>No plan, or a plan without any backup yet.</summary>
    NotProtected,
}

/// <summary>What a thing needing attention is about.</summary>
public enum AttentionKind
{
    /// <summary>A plan's last backup failed.</summary>
    FailedRun,

    /// <summary>The service no longer holds a repository's key.</summary>
    KeyForgotten,

    /// <summary>A repository's destination has little free space left.</summary>
    DestinationNearlyFull,

    /// <summary>The Shadow Backup service is installed but not running, so no backup can run.</summary>
    ServiceNotRunning,
}

/// <summary>
/// Something that needs the user, with what it is about (a plan or repository ID), and its action: a button named
/// <paramref name="ActionText"/> that opens <paramref name="ActionPage"/>.
/// </summary>
public sealed record AttentionItem(AttentionKind Kind, string SubjectId, string Text, string ActionText, PageKind ActionPage);

/// <summary>
/// Home: whether the user is protected (one overall status), each plan's last successful backup, next run and what it
/// waits for, the runs in progress with live progress and cancel, "Back up now" per plan, and what needs attention. It
/// follows <see cref="ServiceSession.Live"/>, so it stays current with the service's event feed and starts again from
/// the feed's snapshot after the service restarts. An administrator sees every account's plans and runs, each marked
/// with its owner. It lives as long as the app (the tray shows its status), so it builds its text again when the user
/// switches the language.
/// </summary>
public sealed partial class HomeViewModel : ObservableObject, IDisposable
{
    /// <summary>How late a plan's backup may be, past its schedule's interval, before Home calls it overdue.</summary>
    public static readonly TimeSpan OverdueGrace = TimeSpan.FromHours(1);

    /// <summary>How often Home looks at the clock again: relative times and "overdue" change without any service event.</summary>
    private static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(1);

    /// <summary>The timeline's length: a backup older than this sits at its end.</summary>
    private static readonly TimeSpan TimelineLength = TimeSpan.FromDays(7);

    private readonly ServiceSession _session;
    private readonly SynchronizationContext? _ui;
    private readonly ITimer _tick;
    private readonly IStrings _strings;
    private readonly TimeProvider _time;

    // What the user closed this session, by kind and subject. An entry goes once its problem is gone (or the app lost
    // the service), so the warning shows again when the problem comes back.
    private readonly HashSet<(AttentionKind Kind, string SubjectId)> _dismissed = [];

    public HomeViewModel(ServiceSession session, IStrings strings, TimeProvider time, ILanguageSwitch language)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(language);
        _session = session;
        _strings = strings;
        _time = time;
        _session.Live.Changed += (_, _) => Refresh();
        _session.PropertyChanged += OnSessionChanged;
        language.Switched += (_, _) => Refresh();
        _ui = SynchronizationContext.Current;
        BackUpNowCommand = new AsyncRelayCommand(BackUpAllAsync);
        Refresh();
        _tick = time.CreateTimer(_ => OnUi(Refresh), null, TickInterval, TickInterval);
    }

    /// <summary>Where the last successful backup sits on the 7-day timeline, from 0 (now) to 1 (7 days or older).</summary>
    [ObservableProperty]
    public partial double TimelinePosition { get; private set; }

    /// <summary>The hero's "Back up now": starts a backup of each of the user's plans.</summary>
    public IAsyncRelayCommand BackUpNowCommand { get; }

    public void Dispose() => _tick.Dispose();

    private Task BackUpAllAsync() => Task.WhenAll(_session.Live.Plans.Values
        .Where(plan => CurrentUser.Owns(plan.OwnerSid))
        .Select(plan => BackUpNowAsync(plan.Id)));

    /// <summary>The overall status.</summary>
    [ObservableProperty]
    public partial ProtectionStatus Status { get; private set; } = ProtectionStatus.NotProtected;

    /// <summary><see cref="Status"/> in words.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>Why the status is what it is.</summary>
    [ObservableProperty]
    public partial string StatusDetail { get; private set; } = string.Empty;

    /// <summary>When the latest successful backup of any plan ended; <see langword="null"/> before the first.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTimeline))]
    public partial DateTimeOffset? LastSuccessAt { get; private set; }

    /// <summary>How long ago <see cref="LastSuccessAt"/> was ("1 h 28 min ago"), or that there is none yet.</summary>
    [ObservableProperty]
    public partial string LastSuccessAgo { get; private set; } = string.Empty;

    /// <summary>The hero's detail line: when and which plan, and the next backup; in the first run, when it comes.</summary>
    [ObservableProperty]
    public partial string HeroDetail { get; private set; } = string.Empty;

    /// <summary>The earliest next scheduled run of any plan; <see langword="null"/> when none is scheduled.</summary>
    [ObservableProperty]
    public partial DateTimeOffset? NextRunAt { get; private set; }

    /// <summary>Plans exist, but none has a backup yet.</summary>
    [ObservableProperty]
    public partial bool IsFirstRun { get; private set; }

    /// <summary>A plan's last successful backup is older than its schedule's interval plus a grace.</summary>
    [ObservableProperty]
    public partial bool IsOverdue { get; private set; }

    /// <summary>Whether the timeline has a last backup to mark.</summary>
    public bool HasTimeline => LastSuccessAt is not null;

    /// <summary>Why the last "Back up now" or cancel did not happen, as the service said; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorMessage { get; private set; } = string.Empty;

    /// <summary>Whether there is an error to show.</summary>
    public bool HasError => ErrorMessage.Length > 0;

    /// <summary>Whether any run is in progress.</summary>
    [ObservableProperty]
    public partial bool HasRuns { get; private set; }

    /// <summary>Whether anything needs attention.</summary>
    [ObservableProperty]
    public partial bool HasAttention { get; private set; }

    /// <summary>The plans, by name.</summary>
    public ObservableCollection<HomePlanItem> Plans { get; } = [];

    /// <summary>The runs in progress, oldest first.</summary>
    public ObservableCollection<HomeRunItem> Runs { get; } = [];

    /// <summary>What needs the user, less what the user closed this session; each shows as its own warning bar.</summary>
    public ObservableCollection<AttentionItem> Attention { get; } = [];

    /// <summary>The repositories with their usage, by name.</summary>
    public ObservableCollection<HomeRepositoryItem> Repositories { get; } = [];

    /// <summary>Whether the service offers a newer version (the Update check found one).</summary>
    [ObservableProperty]
    public partial bool HasUpdate { get; private set; }

    /// <summary>"Version X.Y.Z is available"; empty when no update is offered.</summary>
    [ObservableProperty]
    public partial string UpdateText { get; private set; } = string.Empty;

    /// <summary>The offered release's page with its release notes; <see langword="null"/> when none is offered.</summary>
    [ObservableProperty]
    public partial Uri? ReleaseNotesUrl { get; private set; }

    /// <summary>
    /// Hides <paramref name="item"/>'s warning for this session. It shows again once its problem goes away and comes back,
    /// or after the app reconnects to the service.
    /// </summary>
    public void DismissAttention(AttentionItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (_dismissed.Add((item.Kind, item.SubjectId)))
        {
            Refresh();
        }
    }

    /// <summary>Starts a backup of the plan now (its owner's run), and returns once it started.</summary>
    internal async Task BackUpNowAsync(string planId)
    {
        ErrorMessage = string.Empty;
        try
        {
            // The run belongs to the service: once it started, this call may go; the feed follows it from here.
            using var call = new Plans.PlansClient(_session.Channel).Run(new RunPlanRequest { Plan = planId });
            await call.ResponseStream.MoveNext(CancellationToken.None).ConfigureAwait(true);
        }
        catch (RpcException ex)
        {
            ErrorMessage = ServiceText.Of(_strings, ex);
        }
    }

    /// <summary>Asks the service to cancel the run.</summary>
    internal async Task CancelAsync(string runId)
    {
        ErrorMessage = string.Empty;
        try
        {
            await new Contracts.Runs.RunsClient(_session.Channel).CancelAsync(new CancelRunRequest { RunId = runId });
        }
        catch (RpcException ex)
        {
            ErrorMessage = ServiceText.Of(_strings, ex);
        }
    }

    private void OnUi(Action action)
    {
        if (_ui is null)
        {
            action();
        }
        else
        {
            _ui.Post(_ => action(), null);
        }
    }

    /// <summary>
    /// Whether the plan's last successful backup is older than its schedule allows: the shortest interval of its time
    /// triggers plus <see cref="OverdueGrace"/>. A plan without a backup yet, without a time trigger (drive-connect
    /// or manual only), or paused (the tray says Paused, so Home must not say Overdue), is never overdue.
    /// </summary>
    private static bool IsOverdueAt(PlanInfo plan, DateTimeOffset now) =>
        !plan.Paused
        && plan.LastSucceededAt is { } succeeded
        && ScheduleInterval.Of(plan.Definition) is { } interval
        && now - succeeded.ToDateTimeOffset() > interval + OverdueGrace;

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ServiceSession.Status))
        {
            if (_session.Status is null)
            {
                _dismissed.Clear();
            }

            Refresh();
        }
        else if (e.PropertyName == nameof(ServiceSession.State))
        {
            Refresh();
        }
    }

    private void Refresh()
    {
        var live = _session.Live;
        var showsOwner = _session.IsAdministrator;
        var wallNow = _time.GetUtcNow();

        var plans = live.Plans.Values
            .OrderBy(p => p.Definition.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(p => p.OwnerSid, StringComparer.Ordinal)
            .ToList();
        Sync(Plans, plans, plan => plan.Id, item => item.Id, plan => new HomePlanItem(plan.Id, this), (item, plan) => item.Update(
            plan,
            running: live.ActiveRuns.Values.Any(run => run.Run.Kind == RunKind.Backup && run.Run.PlanId == plan.Id),
            overdue: IsOverdueAt(plan, wallNow),
            showsOwner ? OwnerText.Label(_strings, plan.OwnerSid) : null,
            _strings,
            _time.LocalTimeZone));

        var runs = live.ActiveRuns.Values.OrderBy(run => run.Run.StartedAt).ToList();
        Sync(Runs, runs, run => run.Run.Id, item => item.Id, run => new HomeRunItem(run.Run.Id, this), (item, run) => item.Update(
            run,
            showsOwner ? OwnerText.Label(_strings, run.Run.OwnerSid) : null,
            _strings,
            wallNow,
            _time.LocalTimeZone,
            live.TimeLeftOf(run.Run.Id)));
        HasRuns = Runs.Count > 0;

        var repositories = live.Repositories.Values.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        Sync(Repositories, repositories, repository => repository.Id, item => item.Id, repository => new HomeRepositoryItem(repository.Id), (item, repository) => item.Update(
            repository, live.Usage.GetValueOrDefault(repository.Id), _strings));

        var attention = AttentionOf(live).ToList();
        _dismissed.RemoveWhere(key => !attention.Any(item => (item.Kind, item.SubjectId) == key));
        var shown = attention.Where(item => !_dismissed.Contains((item.Kind, item.SubjectId))).ToList();
        if (!shown.SequenceEqual(Attention))
        {
            Attention.Clear();
            foreach (var item in shown)
            {
                Attention.Add(item);
            }
        }

        HasAttention = Attention.Count > 0;
        var update = UpdateInfo.Offer(live.Update, _strings);
        HasUpdate = update is not null;
        UpdateText = update?.Text ?? string.Empty;
        ReleaseNotesUrl = update?.ReleaseNotesUrl;
        RefreshHero(plans, wallNow);
        var overdue = plans.FirstOrDefault(plan => IsOverdueAt(plan, wallNow));
        IsOverdue = overdue is not null;
        (Status, StatusDetail) = plans switch
        {
            [] => (ProtectionStatus.NotProtected, _strings.Text("Home_StatusDetail_NoPlans")),
            _ when plans.Any(plan => plan.LastSucceededAt is null) => (ProtectionStatus.NotProtected, _strings.Text("Home_StatusDetail_NeverBackedUp")),
            _ when overdue is not null => (ProtectionStatus.NeedsAttention, _strings.Format("Home_StatusDetail_Overdue", overdue.Definition.Name)),
            _ when attention.Count > 0 => (ProtectionStatus.NeedsAttention, _strings.Text("Home_StatusDetail_NeedsAttention")),
            _ => (ProtectionStatus.Protected, _strings.Text("Home_StatusDetail_Protected")),
        };
        StatusText = Status switch
        {
            ProtectionStatus.Protected => _strings.Text("Home_Status_Protected"),
            ProtectionStatus.NeedsAttention when IsOverdue => _strings.Text("Home_Status_Overdue"),
            ProtectionStatus.NeedsAttention => _strings.Text("Home_Status_NeedsAttention"),
            _ when IsFirstRun => _strings.Text("Home_Status_FirstRun"),
            _ => _strings.Text("Home_Status_NotProtected"),
        };
    }

    /// <summary>The hero: the last successful backup across plans, the next run, and the first-run state.</summary>
    private void RefreshHero(List<PlanInfo> plans, DateTimeOffset now)
    {
        var zone = _time.LocalTimeZone;
        var latest = plans
            .Where(plan => plan.LastSucceededAt is not null)
            .MaxBy(plan => plan.LastSucceededAt.ToDateTimeOffset());
        var next = plans
            .Where(plan => !plan.Paused && plan.NextRunAt is not null)
            .MinBy(plan => plan.NextRunAt.ToDateTimeOffset());
        LastSuccessAt = latest?.LastSucceededAt.ToDateTimeOffset();
        NextRunAt = next?.NextRunAt.ToDateTimeOffset();
        IsFirstRun = plans.Count > 0 && latest is null;
        LastSuccessAgo = LastSuccessAt is { } at ? AgoText.Of(_strings, now - at) : _strings.Text("Home_Hero_NoneYet");
        TimelinePosition = LastSuccessAt is { } last ? Math.Clamp((now - last) / TimelineLength, 0, 1) : 0;
        HeroDetail = (latest, next) switch
        {
            (null, null) when plans.Count > 0 => _strings.Format("Home_Hero_FirstRunUnscheduled", plans[0].Definition.Name),
            (null, not null) => _strings.Format("Home_Hero_FirstRun", next.Definition.Name, TimeText.Local(NextRunAt!.Value, zone)),
            (not null, null) => _strings.Format("Home_Hero_Detail", TimeText.Local(LastSuccessAt!.Value, zone), latest.Definition.Name),
            (not null, not null) => _strings.Format(
                "Home_Hero_DetailNext", TimeText.Local(LastSuccessAt!.Value, zone), latest.Definition.Name, TimeText.Local(NextRunAt!.Value, zone)),
            _ => string.Empty,
        };
    }

    /// <summary>
    /// A stopped service, then plans whose last backup failed, then repositories whose key the service no longer holds
    /// or whose destination is nearly full.
    /// </summary>
    private IEnumerable<AttentionItem> AttentionOf(LiveState live)
    {
        if (_session.State == ServiceConnectionState.NotRunning)
        {
            yield return new AttentionItem(
                AttentionKind.ServiceNotRunning,
                string.Empty,
                _strings.Text("Home_Attention_ServiceNotRunning"),
                _strings.Text("Home_AttentionAction_Service"),
                PageKind.Settings);
        }

        foreach (var plan in live.Plans.Values.OrderBy(p => p.Definition.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (plan.LastRun is { Status: RunStatus.Failed } failed)
            {
                yield return new AttentionItem(
                    AttentionKind.FailedRun,
                    plan.Id,
                    _strings.Format("Home_Attention_Failed", plan.Definition.Name, ServiceText.ErrorOf(_strings, failed)),
                    _strings.Text("Home_AttentionAction_Details"),
                    PageKind.Activity);
            }
        }

        foreach (var repository in live.Repositories.Values.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (!repository.KeyStored)
            {
                yield return new AttentionItem(
                    AttentionKind.KeyForgotten,
                    repository.Id,
                    _strings.Format("Home_Attention_KeyForgotten", repository.Name),
                    _strings.Text("Home_AttentionAction_Unlock"),
                    PageKind.Repositories);
            }

            if (live.Usage.GetValueOrDefault(repository.Id) is { } usage && UsageText.IsNearlyFull(usage))
            {
                yield return new AttentionItem(
                    AttentionKind.DestinationNearlyFull,
                    repository.Id,
                    _strings.Format("Home_Attention_NearlyFull", repository.Name, SizeText.Of(_strings, usage.FreeBytes), SizeText.Of(_strings, usage.TotalBytes)),
                    _strings.Text("Home_AttentionAction_Repository"),
                    PageKind.Repositories);
            }
        }
    }

    /// <summary>Makes <paramref name="items"/> show <paramref name="values"/> in order, keeping (and updating) the items whose key stays.</summary>
    private static void Sync<TItem, TValue>(
        ObservableCollection<TItem> items,
        List<TValue> values,
        Func<TValue, string> keyOfValue,
        Func<TItem, string> keyOfItem,
        Func<TValue, TItem> create,
        Action<TItem, TValue> update)
    {
        var keys = values.Select(keyOfValue).ToHashSet(StringComparer.Ordinal);
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (!keys.Contains(keyOfItem(items[i])))
            {
                items.RemoveAt(i);
            }
        }

        for (var index = 0; index < values.Count; index++)
        {
            var key = keyOfValue(values[index]);
            var existing = items.Select((item, at) => (item, at)).FirstOrDefault(pair => keyOfItem(pair.item) == key);
            TItem item;
            if (existing.item is null)
            {
                item = create(values[index]);
                items.Insert(index, item);
            }
            else
            {
                item = existing.item;
                if (existing.at != index)
                {
                    items.Move(existing.at, index);
                }
            }

            update(item, values[index]);
        }
    }

}
