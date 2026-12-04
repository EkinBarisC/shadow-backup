using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// The create/edit form of a plan: everything <c>plan create</c> and <c>plan edit</c> set. The service validates on
/// save; its errors are shown on the field that failed (a source the user cannot read on that source), and no rule is
/// checked here first.
/// </summary>
public sealed partial class PlanEditorViewModel : ObservableObject
{
    // The GFS defaults of ADR 0015, which the service also applies to a plan saved without a retention policy.
    private const double DefaultKeepLast = 0;
    private const double DefaultKeepHourly = 24;
    private const double DefaultKeepDaily = 30;
    private const double DefaultKeepWeekly = 12;
    private const double DefaultKeepMonthly = 60;
    private const double DefaultKeepYearly = double.NaN;

    // Wait for idle (ADR 0020): the defaults the service also applies.
    private const double DefaultIdleMinutes = 10;
    private const double DefaultIdleMaxWaitMinutes = 240;

    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly IPickers _pickers;
    private readonly PlanInfo? _existing;

    /// <summary>The form for a new plan, or for <paramref name="existing"/> (the plan to edit) as given.</summary>
    public PlanEditorViewModel(ServiceSession session, IStrings strings, IPickers pickers, PlanInfo? existing)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(pickers);
        _session = session;
        _strings = strings;
        _pickers = pickers;
        _existing = existing;
        ExcludePresetChoices = ExcludePresets.Create(strings);
        foreach (var preset in ExcludePresetChoices)
        {
            preset.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Excludes));
        }

        Title = strings.Text(existing is null ? "Plans_Editor_NewTitle" : "Plans_Editor_EditTitle");
        if (existing is null)
        {
            KeepLast = DefaultKeepLast;
            KeepHourly = DefaultKeepHourly;
            KeepDaily = DefaultKeepDaily;
            KeepWeekly = DefaultKeepWeekly;
            KeepMonthly = DefaultKeepMonthly;
            KeepYearly = DefaultKeepYearly;
            IdleMinutes = DefaultIdleMinutes;
            IdleMaxWaitMinutes = DefaultIdleMaxWaitMinutes;
        }
        else
        {
            Load(existing.Definition);
        }
    }

    /// <summary>Whether this form creates a plan (rather than edits one).</summary>
    public bool IsNew => _existing is null;

    public string Title { get; }

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NameError { get; private set; } = string.Empty;

    /// <summary>The folders and files to back up, each with the service's error about it.</summary>
    public ObservableCollection<SourceItem> Sources { get; } = [];

    [ObservableProperty]
    public partial string SourcesError { get; private set; } = string.Empty;

    public IReadOnlyList<ExcludePreset> ExcludePresetChoices { get; }

    /// <summary>Further exclude patterns, one per line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Excludes))]
    public partial string CustomExcludes { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ExcludesError { get; private set; } = string.Empty;

    /// <summary>How exclude patterns are written.</summary>
    public string ExcludeSyntaxHint => _strings.Text("Plans_ExcludeSyntaxHint");

    /// <summary>The exclude patterns the plan saves: the selected presets', then the custom ones.</summary>
    public IReadOnlyList<string> Excludes =>
    [
        .. ExcludePresetChoices.Where(preset => preset.IsSelected).SelectMany(preset => preset.Patterns)
            .Concat(CustomExcludes.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase),
    ];

    /// <summary>The registered repositories, by name.</summary>
    public ObservableCollection<RepositoryChoice> RepositoryChoices { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunOnDriveConnect))]
    public partial RepositoryChoice? SelectedRepository { get; set; }

    [ObservableProperty]
    public partial string RepositoryError { get; private set; } = string.Empty;

    /// <summary>The time triggers (interval, daily, weekly).</summary>
    public ObservableCollection<TriggerItem> Triggers { get; } = [];

    /// <summary>Whether the drive-connect trigger is offered: only for a repository on a removable or external disk.</summary>
    public bool CanRunOnDriveConnect => SelectedRepository?.IsRemovable == true;

    /// <summary>Run when the repository's drive is connected.</summary>
    [ObservableProperty]
    public partial bool RunOnDriveConnect { get; set; }

    [ObservableProperty]
    public partial string TriggersError { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool NotOnBattery { get; set; }

    [ObservableProperty]
    public partial bool NotOnMeteredConnection { get; set; }

    /// <summary>Scheduled runs wait until the user has not used the keyboard or mouse for <see cref="IdleMinutes"/> (needs the tray app).</summary>
    [ObservableProperty]
    public partial bool WaitForIdle { get; set; }

    /// <summary>How long the user must be idle, in minutes; NaN (an empty box) for the default.</summary>
    [ObservableProperty]
    public partial double IdleMinutes { get; set; }

    /// <summary>How long a run waits for idle at most before it starts anyway, in minutes; NaN (an empty box) for the default.</summary>
    [ObservableProperty]
    public partial double IdleMaxWaitMinutes { get; set; }

    // Retention: each a number of periods; NaN (an empty box) keeps without limit, 0 turns the rule off.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RetentionSummary))]
    public partial double KeepLast { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RetentionSummary))]
    public partial double KeepHourly { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RetentionSummary))]
    public partial double KeepDaily { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RetentionSummary))]
    public partial double KeepWeekly { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RetentionSummary))]
    public partial double KeepMonthly { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RetentionSummary))]
    public partial double KeepYearly { get; set; }

    /// <summary>What the retention policy keeps, in plain language.</summary>
    public string RetentionSummary => RetentionText.Summary(_strings, KeepLast, KeepHourly, KeepDaily, KeepWeekly, KeepMonthly, KeepYearly);

    [ObservableProperty]
    public partial string RetentionError { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string ConditionsError { get; private set; } = string.Empty;

    /// <summary>Also back up cloud files that are not stored on this PC (downloading them).</summary>
    [ObservableProperty]
    public partial bool IncludeCloudOnlyFiles { get; set; }

    /// <summary>A refusal that is about no field of the form; empty when there is none.</summary>
    [ObservableProperty]
    public partial string ErrorMessage { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSaving { get; private set; }

    /// <summary>Loads the repositories to choose from, keeping the plan's own selected.</summary>
    public async Task LoadAsync()
    {
        try
        {
            var reply = await new Repositories.RepositoriesClient(_session.Channel).ListAsync(new ListRepositoriesRequest()).ResponseAsync.ConfigureAwait(true);
            var wanted = SelectedRepository?.Info.Id ?? _existing?.RepositoryId;
            var driveConnect = RunOnDriveConnect;
            RepositoryChoices.ReplaceWith(reply.Repositories
                .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(r => new RepositoryChoice(r, r.Name)));
            SelectedRepository = RepositoryChoices.FirstOrDefault(choice => choice.Info.Id == wanted)
                ?? (IsNew ? RepositoryChoices.FirstOrDefault() : null);
            RunOnDriveConnect = driveConnect && CanRunOnDriveConnect;
        }
        catch (RpcException ex)
        {
            ErrorMessage = ServiceText.Of(_strings, ex);
        }
    }

    /// <summary>Asks for a folder and adds it as a source (once).</summary>
    [RelayCommand]
    public async Task AddSourceAsync()
    {
        if (await _pickers.PickFolderAsync().ConfigureAwait(true) is { } folder)
        {
            AddSource(folder);
        }
    }

    /// <summary>Adds <paramref name="path"/> as a source, unless it is one already.</summary>
    public void AddSource(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!Sources.Any(source => SamePath(source.Path, path)))
        {
            Sources.Add(new SourceItem(path, this));
        }
    }

    [RelayCommand]
    public void RemoveSource(SourceItem source) => Sources.Remove(source);

    /// <summary>Adds a time trigger (daily at noon until the user changes it) and returns it.</summary>
    public TriggerItem AddTrigger()
    {
        var trigger = new TriggerItem(_strings, this);
        trigger.SetKind(TriggerKind.Daily);
        Triggers.Add(trigger);
        return trigger;
    }

    [RelayCommand]
    private void NewTrigger() => AddTrigger();

    [RelayCommand]
    public void RemoveTrigger(TriggerItem trigger) => Triggers.Remove(trigger);

    /// <summary>Saves the plan through the service; <see langword="false"/> when it refused, with its errors on the fields.</summary>
    public async Task<bool> SaveAsync()
    {
        if (IsSaving)
        {
            return false;
        }

        IsSaving = true;
        ClearErrors();
        try
        {
            var client = new Contracts.Plans.PlansClient(_session.Channel);
            var definition = Definition();
            if (_existing is null)
            {
                await client.CreateAsync(new CreatePlanRequest { Definition = definition }).ResponseAsync.ConfigureAwait(true);
            }
            else
            {
                await client.UpdateAsync(new UpdatePlanRequest { Plan = _existing.Id, Definition = definition }).ResponseAsync.ConfigureAwait(true);
            }

            return true;
        }
        catch (RpcException ex)
        {
            ShowErrors(ex);
            return false;
        }
        finally
        {
            IsSaving = false;
        }
    }

    partial void OnSelectedRepositoryChanged(RepositoryChoice? value)
    {
        if (!CanRunOnDriveConnect)
        {
            RunOnDriveConnect = false;
        }
    }

    /// <summary>The plan as the form shows it, as the service takes it.</summary>
    private PlanDefinition Definition()
    {
        var definition = new PlanDefinition
        {
            Name = Name.Trim(),
            Repository = SelectedRepository?.Info.Id ?? string.Empty,
            Conditions = new PlanConditions
            {
                NotOnBattery = NotOnBattery,
                NotOnMeteredConnection = NotOnMeteredConnection,
                WaitForIdle = WaitForIdle,
                IdleMinutes = Minutes(IdleMinutes),
                IdleMaxWaitMinutes = Minutes(IdleMaxWaitMinutes),
            },
            Retention = new RetentionPolicy(),
            IncludeCloudOnlyFiles = IncludeCloudOnlyFiles,
        };
        definition.Sources.AddRange(Sources.Select(source => source.Path));
        definition.Excludes.AddRange(Excludes);
        definition.Triggers.AddRange(Triggers.Select(trigger => trigger.ToContract()));
        if (RunOnDriveConnect && CanRunOnDriveConnect)
        {
            definition.Triggers.Add(new PlanTrigger { DriveConnect = new DriveConnectTrigger() });
        }

        SetCount(KeepLast, value => definition.Retention.KeepLast = value);
        SetCount(KeepHourly, value => definition.Retention.KeepHourly = value);
        SetCount(KeepDaily, value => definition.Retention.KeepDaily = value);
        SetCount(KeepWeekly, value => definition.Retention.KeepWeekly = value);
        SetCount(KeepMonthly, value => definition.Retention.KeepMonthly = value);
        SetCount(KeepYearly, value => definition.Retention.KeepYearly = value);
        return definition;
    }

    /// <summary>Whole minutes, at least one; 0 (the service's default) for an empty box.</summary>
    private static uint Minutes(double minutes) => double.IsNaN(minutes) ? 0 : (uint)Math.Clamp(Math.Round(minutes), 1, uint.MaxValue);

    private static void SetCount(double count, Action<uint> set)
    {
        if (!double.IsNaN(count))
        {
            set((uint)Math.Clamp(Math.Round(count), 0, uint.MaxValue));
        }
    }

    private void Load(PlanDefinition definition)
    {
        Name = definition.Name;
        foreach (var source in definition.Sources)
        {
            Sources.Add(new SourceItem(source, this));
        }

        var excludes = definition.Excludes.ToList();
        foreach (var preset in ExcludePresetChoices)
        {
            preset.IsSelected = preset.Patterns.All(pattern => excludes.Contains(pattern, StringComparer.OrdinalIgnoreCase));
        }

        var covered = ExcludePresetChoices.Where(p => p.IsSelected).SelectMany(p => p.Patterns).ToHashSet(StringComparer.OrdinalIgnoreCase);
        CustomExcludes = string.Join(Environment.NewLine, excludes.Where(exclude => !covered.Contains(exclude)));

        foreach (var trigger in definition.Triggers)
        {
            if (TriggerItem.From(trigger, _strings, this) is { } item)
            {
                Triggers.Add(item);
            }
            else
            {
                RunOnDriveConnect = true;
            }
        }

        NotOnBattery = definition.Conditions?.NotOnBattery ?? false;
        NotOnMeteredConnection = definition.Conditions?.NotOnMeteredConnection ?? false;
        WaitForIdle = definition.Conditions?.WaitForIdle ?? false;
        IdleMinutes = definition.Conditions is { IdleMinutes: > 0 and var idle } ? idle : DefaultIdleMinutes;
        IdleMaxWaitMinutes = definition.Conditions is { IdleMaxWaitMinutes: > 0 and var wait } ? wait : DefaultIdleMaxWaitMinutes;
        var retention = definition.Retention ?? new RetentionPolicy();
        KeepLast = retention.HasKeepLast ? retention.KeepLast : double.NaN;
        KeepHourly = retention.HasKeepHourly ? retention.KeepHourly : double.NaN;
        KeepDaily = retention.HasKeepDaily ? retention.KeepDaily : double.NaN;
        KeepWeekly = retention.HasKeepWeekly ? retention.KeepWeekly : double.NaN;
        KeepMonthly = retention.HasKeepMonthly ? retention.KeepMonthly : double.NaN;
        KeepYearly = retention.HasKeepYearly ? retention.KeepYearly : double.NaN;
        IncludeCloudOnlyFiles = definition.IncludeCloudOnlyFiles;
    }

    private void ClearErrors()
    {
        NameError = SourcesError = ExcludesError = RepositoryError = TriggersError = RetentionError = ConditionsError = ErrorMessage = string.Empty;
        foreach (var source in Sources)
        {
            source.Error = string.Empty;
        }
    }

    /// <summary>Puts each of the service's field errors on its field; the rest of the refusal goes to <see cref="ErrorMessage"/>.</summary>
    private void ShowErrors(RpcException refusal)
    {
        var shown = false;
        foreach (var violation in FieldViolationTrailer.Of(refusal))
        {
            shown |= Show(violation);
        }

        if (!shown)
        {
            ErrorMessage = ServiceText.Of(_strings, refusal);
        }
    }

    private bool Show(FieldViolation violation)
    {
        switch (violation.Field)
        {
            case PlanFields.Name:
                NameError = ServiceText.Of(_strings, violation);
                return true;
            case PlanFields.Sources when violation.Value.Length > 0 && Sources.FirstOrDefault(s => SamePath(s.Path, violation.Value)) is { } source:
                source.Error = ServiceText.Of(_strings, violation);
                return true;
            case PlanFields.Sources:
                SourcesError = ServiceText.Of(_strings, violation);
                return true;
            case PlanFields.Excludes:
                ExcludesError = ServiceText.Of(_strings, violation);
                return true;
            case PlanFields.Repository:
                RepositoryError = ServiceText.Of(_strings, violation);
                return true;
            case PlanFields.Triggers:
                TriggersError = ServiceText.Of(_strings, violation);
                return true;
            case PlanFields.Retention:
                RetentionError = ServiceText.Of(_strings, violation);
                return true;
            case PlanFields.Conditions:
                ConditionsError = violation.Message;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Whether two paths name the same source, as the service compares them (full, case-insensitive).</summary>
    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a.Trim()), Path.GetFullPath(b.Trim()), StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }
}
