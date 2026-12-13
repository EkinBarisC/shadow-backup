using System.Collections.ObjectModel;
using System.ComponentModel;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// The setup wizard: destination, password, recovery key, sources, schedule, then the first backup. It opens by itself
/// on the first connection that shows the user without plans (or when a setup problem stops the app from reaching the
/// service, which it explains), and never once they have one. Every choice but the destination and the password has a
/// default. It creates the repository and the plan through the service (<c>Repositories.Add</c>, <c>Plans.Create</c>)
/// and starts the plan (<c>Plans.Run</c>); closing it does not stop that backup. Going back keeps what was entered;
/// once a new repository's recovery key is shown, the wizard does not go back past it.
/// </summary>
public sealed partial class SetupWizardViewModel : ObservableObject, IDisposable
{
    /// <summary>The folder the wizard creates the repository in, on the drive the user picks.</summary>
    public const string DestinationFolderName = "ShadowBackup";

    // The steps the rail and "Step n of 6" count.
    private const int StepCount = 6;

    // The schedule's daily run, at noon (when the PC is most likely on).
    private const uint NoonMinuteOfDay = 12 * 60;

    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly IPickers _pickers;
    private readonly IClipboard _clipboard;
    private readonly IPrinter _printer;
    private readonly IVolumes _volumes;
    private readonly IKnownFolders _knownFolders;

    private bool _decided;
    private bool _closed;
    private bool _sourcesSuggested;
    private AddRepositoryReply? _added;
    private string? _addedPath;
    private string? _planId;

    public SetupWizardViewModel(
        ServiceSession session,
        IStrings strings,
        IPickers pickers,
        IClipboard clipboard,
        IPrinter printer,
        IVolumes volumes,
        IKnownFolders knownFolders)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(pickers);
        ArgumentNullException.ThrowIfNull(clipboard);
        ArgumentNullException.ThrowIfNull(printer);
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(knownFolders);
        _session = session;
        _strings = strings;
        _pickers = pickers;
        _clipboard = clipboard;
        _printer = printer;
        _volumes = volumes;
        _knownFolders = knownFolders;
        Repository = new AddRepositoryViewModel(session, strings, pickers);
        Repository.PropertyChanged += OnRepositoryChanged;
        ExcludePresetChoices = ExcludePresets.Create(strings);
        foreach (var preset in ExcludePresetChoices)
        {
            preset.IsSelected = preset.Key is ExcludePresets.Caches or ExcludePresets.Temporary or ExcludePresets.NodeModules or ExcludePresets.RecycleBin;
            preset.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Excludes));
        }

        ScheduleChoices =
        [
            new Choice<SetupSchedule>(SetupSchedule.Hourly, strings.Text("Setup_Schedule_Hourly")),
            new Choice<SetupSchedule>(SetupSchedule.Daily, strings.Text("Setup_Schedule_Daily")),
        ];
        Steps =
        [
            new SetupStepItem(SetupStep.Destination, 1, strings.Text("Setup_Rail_Destination")),
            new SetupStepItem(SetupStep.Password, 2, strings.Text("Setup_Rail_Password")),
            new SetupStepItem(SetupStep.RecoveryKey, 3, strings.Text("Setup_Rail_RecoveryKey")),
            new SetupStepItem(SetupStep.Sources, 4, strings.Text("Setup_Rail_Sources")),
            new SetupStepItem(SetupStep.Schedule, 5, strings.Text("Setup_Rail_Schedule")),
            new SetupStepItem(SetupStep.FirstBackup, 6, strings.Text("Setup_Rail_FirstBackup")),
        ];
        Schedule = ScheduleChoices[0];
        Sources.CollectionChanged += OnSourcesChanged;
        StepTitle = TitleOf(Step);
        UpdateRail();
        session.Live.Changed += OnLiveChanged;
        session.PropertyChanged += OnSessionChanged;
        ShowSetupProblem();
    }

    /// <summary>Stops following the session: the window that showed this ViewModel was replaced (a language switch) or closed.</summary>
    public void Dispose()
    {
        _session.Live.Changed -= OnLiveChanged;
        _session.PropertyChanged -= OnSessionChanged;
    }

    /// <summary>Whether the wizard is shown.</summary>
    [ObservableProperty]
    public partial bool IsOpen { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepNumberText), nameof(StepLead), nameof(NextText))]
    [NotifyPropertyChangedFor(nameof(CanGoBack), nameof(CanGoNext), nameof(IsDestinationStep), nameof(IsPasswordStep), nameof(IsRecoveryKeyStep), nameof(IsSourcesStep), nameof(IsScheduleStep), nameof(IsFirstBackupStep))]
    public partial SetupStep Step { get; private set; }

    /// <summary>The step's title.</summary>
    [ObservableProperty]
    public partial string StepTitle { get; private set; }

    /// <summary>The wizard's steps, for the rail beside the step: which are done (with what they decided), which is shown.</summary>
    public IReadOnlyList<SetupStepItem> Steps { get; }

    /// <summary>"Step 2 of 6".</summary>
    public string StepNumberText => _strings.Format("Setup_StepNumber", (int)Step + 1, StepCount);

    /// <summary>The sentence under the step's title: why the step matters. The schedule's says why its choice is suggested.</summary>
    public string StepLead => Step switch
    {
        SetupStep.Destination => _strings.Text("Setup_Lead_Destination"),
        SetupStep.Password => _strings.Text(IsExistingRepository ? "Setup_ExistingRepository" : "Setup_Lead_Password"),
        SetupStep.RecoveryKey => _strings.Text("Setup_Lead_RecoveryKey"),
        SetupStep.Sources => _strings.Text("Setup_Lead_Sources"),
        SetupStep.Schedule => ScheduleNote,
        _ => _strings.Text("Setup_Lead_FirstBackup"),
    };

    /// <summary>The primary button's label: "Next"; "Start backup" on the schedule; "Close" once the first backup started.</summary>
    public string NextText => _strings.Text(Step switch
    {
        SetupStep.Schedule => "Setup_StartBackup",
        SetupStep.FirstBackup => "Setup_Close",
        _ => "Setup_Next",
    });

    public bool IsDestinationStep => Step == SetupStep.Destination;

    public bool IsPasswordStep => Step == SetupStep.Password;

    public bool IsRecoveryKeyStep => Step == SetupStep.RecoveryKey;

    public bool IsSourcesStep => Step == SetupStep.Sources;

    public bool IsScheduleStep => Step == SetupStep.Schedule;

    public bool IsFirstBackupStep => Step == SetupStep.FirstBackup;

    /// <summary>Whether "Back" goes anywhere: not from the recovery key (the repository is made) nor from the first backup.</summary>
    public bool CanGoBack => Step is SetupStep.Password or SetupStep.Sources or SetupStep.Schedule;

    /// <summary>
    /// Whether "Next" may go on: not while a step is being saved, and not from the recovery key before the user ticked
    /// that it is saved (<see cref="RecoveryKeyViewModel.CanFinish"/>).
    /// </summary>
    public bool CanGoNext => !IsBusy && (Step != SetupStep.RecoveryKey || RecoveryKey is not { CanFinish: false });

    /// <summary>Whether a step is being saved to the service.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoNext))]
    public partial bool IsBusy { get; private set; }

    /// <summary>A problem of the step that is about no one field; empty when there is none.</summary>
    [ObservableProperty]
    public partial string ErrorMessage { get; private set; } = string.Empty;

    // Setup problems: the service is missing, stopped, or the user is not allowed to use it.

    [ObservableProperty]
    public partial bool HasSetupProblem { get; private set; }

    [ObservableProperty]
    public partial string SetupProblemTitle { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string SetupProblemGuidance { get; private set; } = string.Empty;

    // Destination.

    /// <summary>The repository being created or attached: its path, password (or recovery key) and share credentials.</summary>
    public AddRepositoryViewModel Repository { get; }

    /// <summary>The connected drives, removable first; the system drive last.</summary>
    public ObservableCollection<DestinationChoice> Destinations { get; } = [];

    [ObservableProperty]
    public partial DestinationChoice? SelectedDestination { get; set; }

    /// <summary>Back up to a network share (<see cref="SharePath"/>) rather than a drive.</summary>
    [ObservableProperty]
    public partial bool UseShare { get; set; }

    /// <summary>The share folder (<c>\\nas\backups\pc</c>).</summary>
    [ObservableProperty]
    public partial string SharePath { get; set; } = string.Empty;

    /// <summary>Why the destination can't be used as chosen; empty when it can.</summary>
    [ObservableProperty]
    public partial string DestinationError { get; private set; } = string.Empty;

    // Password.

    /// <summary>Whether the destination already holds a repository, so the wizard attaches it with its password or recovery key.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepLead))]
    public partial bool IsExistingRepository { get; private set; }

    /// <summary>What attaching means; shown when <see cref="IsExistingRepository"/>.</summary>
    public string ExistingRepositoryNote => _strings.Text("Setup_ExistingRepository");

    [ObservableProperty]
    public partial PasswordStrength PasswordStrength { get; private set; }

    /// <summary>The password's strength, in words; empty before one is typed.</summary>
    [ObservableProperty]
    public partial string PasswordStrengthText { get; private set; } = string.Empty;

    /// <summary>Whether the password was typed the same in both fields.</summary>
    [ObservableProperty]
    public partial bool PasswordsMatch { get; private set; }

    /// <summary>The strength, and once the second field is typed whether both match: "Strong · both fields match".</summary>
    [ObservableProperty]
    public partial string PasswordCheckText { get; private set; } = string.Empty;

    // Recovery key.

    /// <summary>A new repository's recovery key, shown once; <see langword="null"/> when the repository was attached.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoNext))]
    public partial RecoveryKeyViewModel? RecoveryKey { get; private set; }

    /// <summary>Which group of the key (from 1) the user types back.</summary>
    [ObservableProperty]
    public partial int ConfirmationGroup { get; private set; }

    /// <summary>What to type back.</summary>
    [ObservableProperty]
    public partial string ConfirmationPrompt { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string ConfirmationText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ConfirmationError { get; private set; } = string.Empty;

    // Sources.

    /// <summary>The folders to back up: the user's known folders that hold data, and the ones they added.</summary>
    public ObservableCollection<SuggestedSource> Sources { get; } = [];

    [ObservableProperty]
    public partial string SourcesError { get; private set; } = string.Empty;

    /// <summary>What is left out by default; the user can turn each off.</summary>
    public IReadOnlyList<ExcludePreset> ExcludePresetChoices { get; }

    /// <summary>Further exclude patterns, one per line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Excludes))]
    public partial string CustomExcludes { get; set; } = string.Empty;

    /// <summary>The exclude patterns the plan saves.</summary>
    public IReadOnlyList<string> Excludes =>
    [
        .. ExcludePresetChoices.Where(preset => preset.IsSelected).SelectMany(preset => preset.Patterns)
            .Concat(CustomExcludes.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase),
    ];

    // Schedule.

    public IReadOnlyList<Choice<SetupSchedule>> ScheduleChoices { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHourly), nameof(IsDaily))]
    public partial Choice<SetupSchedule> Schedule { get; set; }

    /// <summary>The "every hour" option card is chosen; choosing it sets <see cref="Schedule"/>.</summary>
    public bool IsHourly
    {
        get => Schedule.Value == SetupSchedule.Hourly;
        set => Choose(SetupSchedule.Hourly, value);
    }

    /// <summary>The "every day at noon" option card is chosen; choosing it sets <see cref="Schedule"/>.</summary>
    public bool IsDaily
    {
        get => Schedule.Value == SetupSchedule.Daily;
        set => Choose(SetupSchedule.Daily, value);
    }

    /// <summary>The "every hour" card's title and when it suits.</summary>
    public string HourlyTitle => ScheduleChoices.First(choice => choice.Value == SetupSchedule.Hourly).Title;

    public string HourlyDescription => _strings.Text("Setup_Schedule_Hourly_Description");

    /// <summary>The "every day at noon" card's title and when it suits.</summary>
    public string DailyTitle => ScheduleChoices.First(choice => choice.Value == SetupSchedule.Daily).Title;

    public string DailyDescription => _strings.Text("Setup_Schedule_Daily_Description");

    /// <summary>Whether "when the drive is connected" is offered: not for a share.</summary>
    [ObservableProperty]
    public partial bool CanRunOnDriveConnect { get; private set; }

    [ObservableProperty]
    public partial bool RunOnDriveConnect { get; set; }

    /// <summary>Why this schedule is suggested.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepLead))]
    public partial string ScheduleNote { get; private set; } = string.Empty;

    // First backup.

    [ObservableProperty]
    public partial bool IsBackingUp { get; private set; }

    [ObservableProperty]
    public partial bool IsFinished { get; private set; }

    /// <summary>Files backed up so far, in words.</summary>
    [ObservableProperty]
    public partial string FilesText { get; private set; } = string.Empty;

    /// <summary>Bytes read so far, in words.</summary>
    [ObservableProperty]
    public partial string BytesText { get; private set; } = string.Empty;

    /// <summary>Files backed up so far, as a number for the "Files" metric.</summary>
    [ObservableProperty]
    public partial string FilesValue { get; private set; } = string.Empty;

    /// <summary>Bytes read so far, as a size for the "Read" metric.</summary>
    [ObservableProperty]
    public partial string ReadValue { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string CurrentPath { get; private set; } = string.Empty;

    /// <summary>How the first backup ended; <see langword="null"/> before it did.</summary>
    [ObservableProperty]
    public partial RunStatus? Outcome { get; private set; }

    [ObservableProperty]
    public partial string OutcomeText { get; private set; } = string.Empty;

    /// <summary>Why it failed; empty when it did not.</summary>
    [ObservableProperty]
    public partial string OutcomeDetail { get; private set; } = string.Empty;

    /// <summary>Reads the connected drives again (a drive was plugged in), keeping the chosen one.</summary>
    [RelayCommand]
    public async Task RefreshDestinationsAsync()
    {
        IReadOnlyList<Volume> volumes;
        try
        {
            volumes = await Task.Run(_volumes.Connected).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = ex.Message;
            return;
        }

        var selected = SelectedDestination?.Root;
        Destinations.ReplaceWith(volumes
            .OrderByDescending(volume => volume.IsRemovable)
            .ThenBy(volume => volume.IsSystem)
            .ThenBy(volume => volume.Root, StringComparer.OrdinalIgnoreCase)
            .Select(volume => new DestinationChoice(volume, _strings)));
        SelectedDestination = Destinations.FirstOrDefault(choice => string.Equals(choice.Root, selected, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Asks for any folder and adds it as a source.</summary>
    [RelayCommand]
    public async Task AddSourceAsync()
    {
        if (await _pickers.PickFolderAsync().ConfigureAwait(true) is { } folder)
        {
            AddSource(folder);
        }
    }

    /// <summary>Adds <paramref name="path"/> as a selected source (selects it when it is one already).</summary>
    public void AddSource(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (Sources.FirstOrDefault(source => SamePath(source.Path, path)) is { } existing)
        {
            existing.IsSelected = true;
            return;
        }

        var source = new SuggestedSource(path, string.Empty);
        Sources.Add(source);
        _ = MeasureAsync(source);
    }

    /// <summary>Goes to the next step, saving what this one decided; stays (with the reason shown) when that fails.</summary>
    [RelayCommand]
    public async Task NextAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            switch (Step)
            {
                case SetupStep.Destination:
                    NextFromDestination();
                    break;
                case SetupStep.Password:
                    await NextFromPasswordAsync().ConfigureAwait(true);
                    break;
                case SetupStep.RecoveryKey:
                    NextFromRecoveryKey();
                    break;
                case SetupStep.Sources:
                    NextFromSources();
                    break;
                case SetupStep.Schedule:
                    await StartFirstBackupAsync().ConfigureAwait(true);
                    break;
                default:
                    Close();
                    break;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Goes back a step, keeping everything entered.</summary>
    public void Back()
    {
        if (!CanGoBack)
        {
            return;
        }

        ErrorMessage = string.Empty;
        GoTo(Step switch
        {
            SetupStep.Password => SetupStep.Destination,
            SetupStep.Sources => RecoveryKey is null ? SetupStep.Password : SetupStep.RecoveryKey,
            _ => SetupStep.Sources,
        });
    }

    /// <summary>Closes the wizard; a first backup in progress goes on.</summary>
    public void Close()
    {
        _closed = true;
        IsOpen = false;
    }

    private void NextFromDestination()
    {
        DestinationError = string.Empty;
        if (Repository.Path.Trim().Length == 0)
        {
            DestinationError = _strings.Text("Setup_DestinationMissing");
            return;
        }

        GoTo(SetupStep.Password);
    }

    private async Task NextFromPasswordAsync()
    {
        if (_added is not null && string.Equals(_addedPath, Repository.Path.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            GoTo(RecoveryKey is null ? SetupStep.Sources : SetupStep.RecoveryKey);
            return;
        }

        if (Repository.CreateNew && Repository.Password.Length == 0)
        {
            ErrorMessage = _strings.Text("Setup_PasswordMissing");
            return;
        }

        var reply = await Repository.SaveAsync().ConfigureAwait(true);
        if (reply is null)
        {
            if (Repository.DestinationHoldsRepository)
            {
                Repository.CreateNew = false;
            }
            else if (Repository.PathError.Length > 0 || Repository.ShareError.Length > 0)
            {
                DestinationError = Repository.PathError.Length > 0 ? Repository.PathError : Repository.ShareError;
                GoTo(SetupStep.Destination);
            }

            return;
        }

        _added = reply;
        _addedPath = Repository.Path.Trim();
        SuggestSchedule(reply.Repository);
        if (reply.RecoveryKey.Length > 0)
        {
            ConfirmationGroup = Random.Shared.Next(1, reply.RecoveryKey.Split('-').Length + 1);
            RecoveryKey = new RecoveryKeyViewModel(
                reply.Repository.Name, reply.RecoveryKey, isNewRepository: true, _strings, _clipboard, _pickers, _printer, ConfirmationGroup);
            RecoveryKey.PropertyChanged += OnRecoveryKeyChanged;
            ConfirmationPrompt = _strings.Format("Setup_ConfirmPrompt", ConfirmationGroup);
            GoTo(SetupStep.RecoveryKey);
        }
        else
        {
            GoTo(SetupStep.Sources);
        }
    }

    private void NextFromRecoveryKey()
    {
        // The button is off until then; the key is shown only now, so it must be kept before going on.
        if (RecoveryKey is not { CanFinish: true })
        {
            return;
        }

        var groups = RecoveryKey!.Key.Split('-');
        var typed = ConfirmationText.Replace("-", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal);
        if (typed.Length == 0)
        {
            ConfirmationError = _strings.Format("Setup_ConfirmMissing", ConfirmationGroup);
        }
        else if (!string.Equals(typed, groups[ConfirmationGroup - 1], StringComparison.OrdinalIgnoreCase))
        {
            ConfirmationError = _strings.Format("Setup_ConfirmWrong", ConfirmationGroup);
        }
        else
        {
            ConfirmationError = string.Empty;
            GoTo(SetupStep.Sources);
        }
    }

    private void NextFromSources()
    {
        SourcesError = Sources.Any(source => source.IsSelected) ? string.Empty : _strings.Text("Setup_SourcesMissing");
        if (SourcesError.Length == 0)
        {
            GoTo(SetupStep.Schedule);
        }
    }

    /// <summary>Creates the plan (once) and starts its first backup.</summary>
    private async Task StartFirstBackupAsync()
    {
        var client = new Contracts.Plans.PlansClient(_session.Channel);
        if (_planId is null)
        {
            foreach (var source in Sources)
            {
                source.Error = string.Empty;
            }

            try
            {
                var created = await client.CreateAsync(new CreatePlanRequest { Definition = Definition() }).ResponseAsync.ConfigureAwait(true);
                _planId = created.Plan.Id;
            }
            catch (RpcException ex)
            {
                ShowPlanRefusal(ex);
                return;
            }
        }

        IsBackingUp = true;
        GoTo(SetupStep.FirstBackup);
        try
        {
            // Leaving the stream does not stop the run; the feed reports its progress and its end.
            using var call = client.Run(new RunPlanRequest { Plan = _planId });
            if (await call.ResponseStream.MoveNext(CancellationToken.None).ConfigureAwait(true)
                && call.ResponseStream.Current.Started is { } started
                && _session.Live.ActiveRuns.TryGetValue(started.Id, out var live))
            {
                ShowProgress(live.Progress);
            }
        }
        catch (RpcException ex)
        {
            IsBackingUp = false;
            ErrorMessage = ServiceText.Of(_strings, ex);
        }
    }

    private PlanDefinition Definition()
    {
        var definition = new PlanDefinition
        {
            Name = _strings.Text("Setup_PlanName"),
            Repository = _added!.Repository.Id,
        };
        definition.Sources.AddRange(Sources.Where(source => source.IsSelected).Select(source => source.Path));
        definition.Excludes.AddRange(Excludes);
        definition.Triggers.Add(Schedule.Value == SetupSchedule.Hourly
            ? new PlanTrigger { Interval = new IntervalTrigger { Every = Google.Protobuf.WellKnownTypes.Duration.FromTimeSpan(TimeSpan.FromHours(1)) } }
            : new PlanTrigger { Daily = new DailyTrigger { MinuteOfDay = NoonMinuteOfDay } });
        if (RunOnDriveConnect && CanRunOnDriveConnect)
        {
            definition.Triggers.Add(new PlanTrigger { DriveConnect = new DriveConnectTrigger() });
        }

        return definition;
    }

    /// <summary>Shows the service's refusal of the plan: a source's error on that source (and back to the sources).</summary>
    private void ShowPlanRefusal(RpcException refusal)
    {
        var onSources = false;
        foreach (var violation in FieldViolationTrailer.Of(refusal).Where(v => v.Field == PlanFields.Sources))
        {
            if (Sources.FirstOrDefault(source => violation.Value.Length > 0 && SamePath(source.Path, violation.Value)) is { } source)
            {
                source.Error = ServiceText.Of(_strings, violation);
            }
            else
            {
                SourcesError = ServiceText.Of(_strings, violation);
            }

            onSources = true;
        }

        if (onSources)
        {
            GoTo(SetupStep.Sources);
        }
        else
        {
            ErrorMessage = refusal.Status.Detail;
        }
    }

    /// <summary>Hourly for a disk or share that is always there; when the drive is connected, and daily, for a removable disk.</summary>
    private void SuggestSchedule(RepositoryInfo repository)
    {
        var removable = repository.DestinationKind == DestinationKind.External || !UseShare && SelectedDestination?.IsRemovable == true;
        CanRunOnDriveConnect = repository.DestinationKind != DestinationKind.Smb;
        RunOnDriveConnect = removable && CanRunOnDriveConnect;
        Schedule = ScheduleChoices.First(choice => choice.Value == (removable ? SetupSchedule.Daily : SetupSchedule.Hourly));
        ScheduleNote = _strings.Text(removable ? "Setup_ScheduleNote_Removable" : "Setup_ScheduleNote_AlwaysThere");
    }

    private void GoTo(SetupStep step)
    {
        Step = step;
        StepTitle = TitleOf(step);
        UpdateRail();
        if (step == SetupStep.Sources && !_sourcesSuggested)
        {
            _sourcesSuggested = true;
            _ = SuggestSourcesAsync();
        }
    }

    /// <summary>Marks each step on the rail done, current or coming, and sums up the done ones.</summary>
    private void UpdateRail()
    {
        foreach (var item in Steps)
        {
            item.State = item.Step < Step ? SetupStepState.Done : item.Step == Step ? SetupStepState.Current : SetupStepState.Coming;
            item.Decision = item.IsDone ? DecisionOf(item.Step) : string.Empty;
        }
    }

    private string DecisionOf(SetupStep step) => step switch
    {
        SetupStep.Destination => UseShare ? SharePath.Trim() : SelectedDestination?.Title ?? string.Empty,
        SetupStep.Password => IsExistingRepository ? string.Empty : PasswordStrengthText,
        SetupStep.RecoveryKey => RecoveryKey is null ? string.Empty : _strings.Text("Setup_Summary_KeySaved"),
        SetupStep.Sources => SourcesTotalText,
        SetupStep.Schedule => Schedule.Title,
        _ => string.Empty,
    };

    /// <summary>How many folders are ticked and how much they hold: "2 folders, 9.1 GB" (the size once they are measured).</summary>
    public string SourcesTotalText
    {
        get
        {
            var selected = Sources.Where(source => source.IsSelected).ToList();
            var count = selected.Count == 1 ? _strings.Text("Setup_Sources_OneFolder") : _strings.Format("Setup_Sources_Folders", selected.Count);
            return selected.All(source => source.Bytes is not null)
                ? _strings.Format("Setup_Sources_Total", count, SizeText.Of(_strings, selected.Sum(source => source.Bytes!.Value)))
                : count;
        }
    }

    private string TitleOf(SetupStep step) => step switch
    {
        SetupStep.Destination => _strings.Text("Setup_Step_Destination"),
        SetupStep.Password => _strings.Text("Setup_Step_Password"),
        SetupStep.RecoveryKey => _strings.Text("Setup_Step_RecoveryKey"),
        SetupStep.Sources => _strings.Text("Setup_Step_Sources"),
        SetupStep.Schedule => _strings.Text("Setup_Step_Schedule"),
        _ => _strings.Text("Setup_Step_FirstBackup"),
    };

    /// <summary>Lists the user's known folders that exist and hold data, selected, then measures each in the background.</summary>
    private async Task SuggestSourcesAsync()
    {
        IReadOnlyList<KnownFolder> folders;
        try
        {
            folders = await Task.Run(() => _knownFolders.Suggested().Where(folder => HoldsData(folder.Path)).ToList()).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SourcesError = ex.Message;
            return;
        }

        var position = 0;
        foreach (var folder in folders)
        {
            if (Sources.Any(source => SamePath(source.Path, folder.Path)))
            {
                continue;
            }

            var source = new SuggestedSource(folder.Path, folder.IsOneDrive ? _strings.Text("Setup_Source_OneDrive") : string.Empty);
            Sources.Insert(position++, source);
            _ = MeasureAsync(source);
        }
    }

    private async Task MeasureAsync(SuggestedSource source)
    {
        var bytes = await Task.Run(() => SizeOf(source.Path)).ConfigureAwait(true);
        source.Bytes = bytes;
        source.SizeText = SizeText.Of(_strings, bytes);
    }

    private static bool HoldsData(string path)
    {
        try
        {
            return Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The bytes of the files under <paramref name="path"/> that can be read; links are not followed.</summary>
    private static long SizeOf(string path)
    {
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            return new DirectoryInfo(path).EnumerateFiles("*", options).Sum(file => file.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    partial void OnScheduleChanged(Choice<SetupSchedule> value) => UpdateRail();

    private void Choose(SetupSchedule schedule, bool chosen)
    {
        if (chosen)
        {
            Schedule = ScheduleChoices.First(choice => choice.Value == schedule);
        }
    }

    partial void OnSelectedDestinationChanged(DestinationChoice? value)
    {
        if (value is not null)
        {
            UseShare = false;
        }

        UpdatePath();
    }

    partial void OnUseShareChanged(bool value) => UpdatePath();

    partial void OnSharePathChanged(string value) => UpdatePath();

    private void UpdatePath()
    {
        DestinationError = string.Empty;
        Repository.Path = UseShare ? SharePath.Trim()
            : SelectedDestination is { } drive ? Path.Combine(drive.Root, DestinationFolderName)
            : string.Empty;
    }

    private void OnRepositoryChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AddRepositoryViewModel.Password):
                PasswordStrength = PasswordStrengths.Of(Repository.Password);
                PasswordStrengthText = PasswordStrengths.Name(PasswordStrength, _strings);
                ShowPasswordCheck();
                break;
            case nameof(AddRepositoryViewModel.ConfirmPassword):
                ShowPasswordCheck();
                break;
            case nameof(AddRepositoryViewModel.CreateNew):
                IsExistingRepository = Repository.AttachExisting;
                break;
            case nameof(AddRepositoryViewModel.Path):
                // Another destination may hold no repository: start again from creating one.
                if (Repository.AttachExisting && !string.Equals(_addedPath, Repository.Path.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    Repository.CreateNew = true;
                }

                break;
        }
    }

    private void OnSourcesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        foreach (var source in e.NewItems?.OfType<SuggestedSource>() ?? [])
        {
            source.PropertyChanged += OnSourceChanged;
        }

        OnPropertyChanged(nameof(SourcesTotalText));
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SuggestedSource.IsSelected) or nameof(SuggestedSource.SizeText))
        {
            OnPropertyChanged(nameof(SourcesTotalText));
        }
    }

    private void OnRecoveryKeyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RecoveryKeyViewModel.CanFinish))
        {
            OnPropertyChanged(nameof(CanGoNext));
        }
    }

    private void ShowPasswordCheck()
    {
        PasswordsMatch = PasswordStrengths.Match(Repository.Password, Repository.ConfirmPassword);
        PasswordCheckText = Repository.ConfirmPassword.Length == 0 || PasswordStrengthText.Length == 0
            ? PasswordStrengthText
            : _strings.Format("Setup_PasswordCheck", PasswordStrengthText, _strings.Text(PasswordsMatch ? "Setup_Password_Match" : "Setup_Password_Differ"));
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ServiceSession.State))
        {
            return;
        }

        ShowSetupProblem();

        // A first start that cannot reach the service: the wizard explains the setup problem (once: closed, it stays
        // closed until the service shows the user without plans).
        if (!_decided && !_closed && _session.State is ServiceConnectionState.NotInstalled or ServiceConnectionState.NotAMember)
        {
            IsOpen = true;
        }
    }

    private void ShowSetupProblem()
    {
        var state = _session.State;
        HasSetupProblem = state.IsProblem();
        SetupProblemTitle = HasSetupProblem ? ConnectionText.Title(_strings, state) : string.Empty;
        SetupProblemGuidance = HasSetupProblem ? ConnectionText.Guidance(_strings, state) : string.Empty;
    }

    private void OnLiveChanged(object? sender, ServiceEvent e)
    {
        switch (e.EventCase)
        {
            case ServiceEvent.EventOneofCase.InitialState when !_decided:
                // Decided once, on the first connection: open for a user without plans; never for one with a plan.
                _decided = true;
                var hasPlan = _session.Live.Plans.Values.Any(plan => CurrentUser.Owns(plan.OwnerSid));
                if (!hasPlan)
                {
                    IsOpen = true;
                    _ = RefreshDestinationsAsync();
                }
                else if (IsOpen && Step == SetupStep.Destination)
                {
                    IsOpen = false;
                }

                break;
            case ServiceEvent.EventOneofCase.RunProgress when _planId is not null
                && _session.Live.ActiveRuns.TryGetValue(e.RunProgress.RunId, out var live) && live.Run.PlanId == _planId && live.Run.Kind == RunKind.Backup:
                ShowProgress(e.RunProgress);
                break;
            case ServiceEvent.EventOneofCase.RunEnded when _planId is not null && e.RunEnded.PlanId == _planId && e.RunEnded.Kind == RunKind.Backup && !IsFinished:
                Finish(e.RunEnded);
                break;
        }
    }

    private void ShowProgress(RunProgressEvent? progress)
    {
        if (progress is not { ProgressCase: RunProgressEvent.ProgressOneofCase.Backup, Backup: var backup })
        {
            return;
        }

        FilesText = backup.Files == 1 ? _strings.Text("Home_Run_OneFile") : _strings.Format("Home_Run_Files", backup.Files);
        BytesText = _strings.Format("Home_Run_Bytes", SizeText.Of(_strings, backup.BytesRead));
        FilesValue = _strings.Format("Setup_FileCount", backup.Files);
        ReadValue = SizeText.Of(_strings, backup.BytesRead);
        CurrentPath = backup.CurrentPath;
    }

    private void Finish(RunInfo run)
    {
        IsBackingUp = false;
        IsFinished = true;
        Outcome = run.Status;
        OutcomeText = RunText.Outcome(_strings, run.Status);
        OutcomeDetail = ServiceText.ErrorOf(_strings, run);
        CurrentPath = string.Empty;
    }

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
