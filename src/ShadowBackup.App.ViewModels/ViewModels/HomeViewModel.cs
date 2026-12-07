using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;

using CommunityToolkit.Mvvm.ComponentModel;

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
}

/// <summary>Something that needs the user, with what it is about (a plan or repository ID) to act on it.</summary>
public sealed record AttentionItem(AttentionKind Kind, string SubjectId, string Text);

/// <summary>
/// Home: whether the user is protected (one overall status), each plan's last successful backup, next run and what it
/// waits for, the runs in progress with live progress and cancel, "Back up now" per plan, and what needs attention. It
/// follows <see cref="ServiceSession.Live"/>, so it stays current with the service's event feed and starts again from
/// the feed's snapshot after the service restarts. An administrator sees every account's plans and runs, each marked
/// with its owner. It lives as long as the app (the tray shows its status), so it builds its text again when the user
/// switches the language.
/// </summary>
public sealed partial class HomeViewModel : ObservableObject
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly TimeProvider _time;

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
        Refresh();
    }

    /// <summary>The overall status.</summary>
    [ObservableProperty]
    public partial ProtectionStatus Status { get; private set; } = ProtectionStatus.NotProtected;

    /// <summary><see cref="Status"/> in words.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>Why the status is what it is.</summary>
    [ObservableProperty]
    public partial string StatusDetail { get; private set; } = string.Empty;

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

    /// <summary>What needs the user.</summary>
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

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ServiceSession.Status))
        {
            Refresh();
        }
    }

    private void Refresh()
    {
        var live = _session.Live;
        var showsOwner = _session.IsAdministrator;
        var now = _time.GetTimestamp();

        var plans = live.Plans.Values
            .OrderBy(p => p.Definition.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(p => p.OwnerSid, StringComparer.Ordinal)
            .ToList();
        Sync(Plans, plans, plan => plan.Id, item => item.Id, plan => new HomePlanItem(plan.Id, this), (item, plan) => item.Update(
            plan,
            running: live.ActiveRuns.Values.Any(run => run.Run.Kind == RunKind.Backup && run.Run.PlanId == plan.Id),
            showsOwner ? OwnerText.Label(_strings, plan.OwnerSid) : null,
            _strings,
            _time.LocalTimeZone));

        var runs = live.ActiveRuns.Values.OrderBy(run => run.Run.StartedAt).ToList();
        Sync(Runs, runs, run => run.Run.Id, item => item.Id, run => new HomeRunItem(run.Run.Id, this), (item, run) => item.Update(
            run,
            showsOwner ? OwnerText.Label(_strings, run.Run.OwnerSid) : null,
            _strings,
            _time.GetElapsedTime(0, now)));
        HasRuns = Runs.Count > 0;

        var repositories = live.Repositories.Values.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        Sync(Repositories, repositories, repository => repository.Id, item => item.Id, repository => new HomeRepositoryItem(repository.Id), (item, repository) => item.Update(
            repository, live.Usage.GetValueOrDefault(repository.Id), _strings));

        var attention = AttentionOf(live).ToList();
        if (!attention.SequenceEqual(Attention))
        {
            Attention.Clear();
            foreach (var item in attention)
            {
                Attention.Add(item);
            }
        }

        HasAttention = Attention.Count > 0;
        var update = UpdateInfo.Available(live.Update);
        HasUpdate = update is not null;
        UpdateText = update is null ? string.Empty : _strings.Format("Update_Available", update.Version);
        ReleaseNotesUrl = UpdateInfo.ReleaseNotes(update);
        (Status, StatusDetail) = plans switch
        {
            [] => (ProtectionStatus.NotProtected, _strings.Text("Home_StatusDetail_NoPlans")),
            _ when plans.Any(plan => plan.LastSucceededAt is null) => (ProtectionStatus.NotProtected, _strings.Text("Home_StatusDetail_NeverBackedUp")),
            _ when attention.Count > 0 => (ProtectionStatus.NeedsAttention, _strings.Text("Home_StatusDetail_NeedsAttention")),
            _ => (ProtectionStatus.Protected, _strings.Text("Home_StatusDetail_Protected")),
        };
        StatusText = Status switch
        {
            ProtectionStatus.Protected => _strings.Text("Home_Status_Protected"),
            ProtectionStatus.NeedsAttention => _strings.Text("Home_Status_NeedsAttention"),
            _ => _strings.Text("Home_Status_NotProtected"),
        };
    }

    /// <summary>Plans whose last backup failed, then repositories whose key the service no longer holds.</summary>
    private IEnumerable<AttentionItem> AttentionOf(LiveState live)
    {
        foreach (var plan in live.Plans.Values.OrderBy(p => p.Definition.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (plan.LastRun is { Status: RunStatus.Failed } failed)
            {
                yield return new AttentionItem(AttentionKind.FailedRun, plan.Id, _strings.Format("Home_Attention_Failed", plan.Definition.Name, ServiceText.ErrorOf(_strings, failed)));
            }
        }

        foreach (var repository in live.Repositories.Values.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (!repository.KeyStored)
            {
                yield return new AttentionItem(AttentionKind.KeyForgotten, repository.Id, _strings.Format("Home_Attention_KeyForgotten", repository.Name));
            }

            if (live.Usage.GetValueOrDefault(repository.Id) is { } usage && UsageText.IsNearlyFull(usage))
            {
                yield return new AttentionItem(
                    AttentionKind.DestinationNearlyFull,
                    repository.Id,
                    _strings.Format("Home_Attention_NearlyFull", repository.Name, SizeText.Of(_strings, usage.FreeBytes), SizeText.Of(_strings, usage.TotalBytes)));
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
