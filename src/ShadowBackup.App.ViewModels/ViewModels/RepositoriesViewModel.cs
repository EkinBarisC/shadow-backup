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
/// Repositories: everything <c>repo</c> does. The list shows each registered repository's destination, usage, whether
/// its key is stored and its maintenance schedule, kept current by the event feed. Any member can add one (create or
/// attach), forget a key and unlock it again, make a new recovery key (shown once) and verify on demand; changing the
/// password, removing a registration and editing maintenance need an administrator, so for anyone else they are
/// disabled with "Restart as administrator" (an elevated, window-only instance).
/// </summary>
public sealed partial class RepositoriesViewModel : ObservableObject, IDisposable
{
    /// <summary>The share of packs an on-demand data verify reads, as the default maintenance schedule does.</summary>
    public const double DataSampleShare = 0.05;

    /// <summary>How many recent verify and prune runs each repository lists.</summary>
    public const int RecentMaintenanceCount = 3;

    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly IPickers _pickers;
    private readonly IClipboard _clipboard;
    private readonly IPrinter _printer;
    private readonly IElevation _elevation;
    private readonly IConfirmations _confirmations;
    private readonly IVolumes _volumes;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, MaintenanceInfo> _maintenance = new(StringComparer.Ordinal);

    /// <summary>About how long each verify in progress has left, by run ID.</summary>
    private readonly Dictionary<string, TimeLeft> _verifyTimeLeft = new(StringComparer.Ordinal);

    public RepositoriesViewModel(
        ServiceSession session, IStrings strings, IPickers pickers, IClipboard clipboard, IPrinter printer, IElevation elevation, IConfirmations confirmations, IVolumes volumes,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(pickers);
        ArgumentNullException.ThrowIfNull(clipboard);
        ArgumentNullException.ThrowIfNull(printer);
        ArgumentNullException.ThrowIfNull(elevation);
        ArgumentNullException.ThrowIfNull(confirmations);
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(time);
        _session = session;
        _strings = strings;
        _pickers = pickers;
        _clipboard = clipboard;
        _printer = printer;
        _elevation = elevation;
        _confirmations = confirmations;
        _volumes = volumes;
        _time = time;
        _session.Live.Changed += OnLiveChanged;
        _session.PropertyChanged += OnSessionChanged;
        Sync();
    }

    /// <summary>Stops following the session: the window that showed this ViewModel was replaced (a language switch) or closed.</summary>
    public void Dispose()
    {
        _session.Live.Changed -= OnLiveChanged;
        _session.PropertyChanged -= OnSessionChanged;
    }

    /// <summary>The registered repositories, by name.</summary>
    public ObservableCollection<RepositoryItem> Repositories { get; } = [];

    /// <summary>Whether the service treats the user as an administrator.</summary>
    public bool IsAdministrator => _session.IsAdministrator;

    public bool CanChangePassword => IsAdministrator;

    public bool CanRemove => IsAdministrator;

    public bool CanEditMaintenance => IsAdministrator;

    /// <summary>Whether the administrator-only actions are unavailable, so "Restart as administrator" is offered.</summary>
    public bool NeedsAdministrator => _session.Status is not null && !IsAdministrator;

    /// <summary>Why the administrator-only actions are unavailable, and how to get them.</summary>
    public string AdministratorNote => _strings.Text("Repositories_AdministratorNote");

    /// <summary>Why the last action failed; empty when it did not.</summary>
    [ObservableProperty]
    public partial string ErrorMessage { get; private set; } = string.Empty;

    /// <summary>The "add repository" form when open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAddOpen))]
    [NotifyPropertyChangedFor(nameof(IsSidePanelOpen))]
    public partial AddRepositoryViewModel? Add { get; private set; }

    /// <summary>A recovery key being shown, once; <see langword="null"/> otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecoveryKeyOpen))]
    [NotifyCanExecuteChangedFor(nameof(CloseRecoveryKeyCommand))]
    public partial RecoveryKeyViewModel? RecoveryKey { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirmForgetKey))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmForgetKeyCommand))]
    public partial RepositoryItem? PendingForgetKey { get; private set; }

    /// <summary>What forgetting <see cref="PendingForgetKey"/>'s key stops, to confirm.</summary>
    [ObservableProperty]
    public partial string ForgetKeyConfirmation { get; private set; } = string.Empty;

    /// <summary>
    /// The user ticked "I know this repository's password or recovery key": without it the key is not forgotten, so
    /// nobody locks themselves out of their backups by accident.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirmForgetKey))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmForgetKeyCommand))]
    public partial bool ForgetKeyAcknowledged { get; set; }

    /// <summary>Whether "Forget key" may run: a key is pending and the user acknowledged knowing the password or recovery key.</summary>
    public bool CanConfirmForgetKey => PendingForgetKey is not null && ForgetKeyAcknowledged;

    /// <summary>The repository being unlocked with its password.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnlockOpen))]
    [NotifyPropertyChangedFor(nameof(IsSidePanelOpen))]
    public partial RepositoryItem? PendingUnlock { get; private set; }

    [ObservableProperty]
    public partial string UnlockPassword { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string UnlockError { get; private set; } = string.Empty;

    /// <summary>The repository whose password is being changed (administrators).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChangePasswordOpen))]
    [NotifyPropertyChangedFor(nameof(ChangePasswordDescription))]
    public partial RepositoryItem? PendingChangePassword { get; private set; }

    /// <summary>Which repository, and that the new password applies everywhere while the recovery key stays.</summary>
    public string ChangePasswordDescription =>
        PendingChangePassword is { } repository ? _strings.Format("ChangePassword_Description", repository.Destination) : string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewPasswordStrength))]
    [NotifyPropertyChangedFor(nameof(NewPasswordStrengthText))]
    [NotifyPropertyChangedFor(nameof(PasswordsMatch))]
    [NotifyPropertyChangedFor(nameof(PasswordMatchText))]
    public partial string NewPassword { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordsMatch))]
    [NotifyPropertyChangedFor(nameof(PasswordMatchText))]
    public partial string ConfirmNewPassword { get; set; } = string.Empty;

    /// <summary>How strong the new password looks (length and kinds of characters).</summary>
    public PasswordStrength NewPasswordStrength => PasswordStrengths.Of(NewPassword);

    /// <summary>"Strong · 22 characters"; empty before anything is typed.</summary>
    public string NewPasswordStrengthText => NewPassword.Length == 0
        ? string.Empty
        : _strings.Format("ChangePassword_Strength", PasswordStrengths.Name(NewPasswordStrength, _strings), NewPassword.Length);

    /// <summary>Whether both entries are typed and the same.</summary>
    public bool PasswordsMatch => PasswordStrengths.Match(NewPassword, ConfirmNewPassword);

    /// <summary>Whether the two entries match, once the second is typed; empty before.</summary>
    public string PasswordMatchText => ConfirmNewPassword.Length == 0
        ? string.Empty
        : _strings.Text(PasswordsMatch ? "ChangePassword_Match" : "AddRepository_PasswordsDiffer");

    [ObservableProperty]
    public partial string PasswordError { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial RepositoryItem? PendingRemove { get; private set; }

    /// <summary>What removing <see cref="PendingRemove"/> does (its backups stay), to confirm.</summary>
    [ObservableProperty]
    public partial string RemoveConfirmation { get; private set; } = string.Empty;

    /// <summary>The maintenance schedule form when open (administrators).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMaintenanceOpen))]
    [NotifyPropertyChangedFor(nameof(IsSidePanelOpen))]
    public partial MaintenanceEditorViewModel? Maintenance { get; private set; }

    /// <summary>Whether the add form shows.</summary>
    public bool IsAddOpen => Add is not null;

    /// <summary>Whether a recovery key shows.</summary>
    public bool IsRecoveryKeyOpen => RecoveryKey is not null;

    /// <summary>Whether the unlock form shows.</summary>
    public bool IsUnlockOpen => PendingUnlock is not null;

    /// <summary>Whether the change password form shows.</summary>
    public bool IsChangePasswordOpen => PendingChangePassword is not null;

    /// <summary>Whether the maintenance form shows.</summary>
    public bool IsMaintenanceOpen => Maintenance is not null;

    /// <summary>Whether any side pane shows: the side panel takes room only then.</summary>
    public bool IsSidePanelOpen => IsAddOpen || IsUnlockOpen || IsMaintenanceOpen;

    /// <summary>Reads each repository's maintenance schedule again (the list itself follows the event feed).</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var reply = await Client().ListAsync(new ListRepositoriesRequest()).ResponseAsync.ConfigureAwait(true);
            foreach (var repository in reply.Repositories)
            {
                await LoadMaintenanceAsync(repository.Id).ConfigureAwait(true);
            }

            ErrorMessage = string.Empty;
            Sync(reply.Repositories);
            foreach (var repository in reply.Repositories)
            {
                await LoadRecentMaintenanceAsync(repository.Id).ConfigureAwait(true);
            }
        }
        catch (RpcException ex)
        {
            ErrorMessage = ServiceText.Of(_strings, ex);
        }
    }

    /// <summary>Starts an elevated, window-only instance for the administrator-only actions.</summary>
    [RelayCommand]
    public void RestartAsAdministrator() => _elevation.RestartElevated();

    /// <summary>Opens the "add repository" form.</summary>
    [RelayCommand]
    public void StartAdd()
    {
        Add = new AddRepositoryViewModel(_session, _strings, _pickers, _volumes);
        _ = Add.RefreshDrivesAsync();
    }

    [RelayCommand]
    public void CloseAdd() => Add = null;

    /// <summary>Adds the repository the form describes; a new repository's recovery key is then shown, once.</summary>
    [RelayCommand]
    public async Task<bool> SaveAddAsync()
    {
        if (Add is not { } form || await form.SaveAsync().ConfigureAwait(true) is not { } reply)
        {
            return false;
        }

        if (Add == form)
        {
            CloseAdd();
        }

        await AddedAsync(reply.Repository).ConfigureAwait(true);
        if (reply.RecoveryKey.Length > 0)
        {
            RecoveryKey = new RecoveryKeyViewModel(reply.Repository.Name, reply.RecoveryKey, isNewRepository: true, _strings, _clipboard, _pickers, _printer);
        }

        return true;
    }

    /// <summary>Closes the recovery key once the user said it is saved; it is not shown again.</summary>
    [RelayCommand(CanExecute = nameof(CanCloseRecoveryKey))]
    public void CloseRecoveryKey()
    {
        if (CanCloseRecoveryKey())
        {
            RecoveryKey = null;
        }
    }

    private bool CanCloseRecoveryKey() => RecoveryKey is { CanFinish: true };

    partial void OnRecoveryKeyChanged(RecoveryKeyViewModel? oldValue, RecoveryKeyViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnRecoveryKeyPropertyChanged;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnRecoveryKeyPropertyChanged;
        }
    }

    private void OnRecoveryKeyPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RecoveryKeyViewModel.CanFinish))
        {
            CloseRecoveryKeyCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>
    /// "Forget key": a dialog says what it stops, and "Forget key" stays disabled until the user ticks that they know
    /// the password or recovery key; then the stored key is forgotten.
    /// </summary>
    [RelayCommand]
    private async Task ForgetKeyAsync(RepositoryItem repository)
    {
        RequestForgetKey(repository);
        var answer = await _confirmations.AskAsync(new Confirmation(
            _strings.Text("Repositories_ForgetKeyTitle"), ForgetKeyConfirmation, _strings.Text("Repositories_ForgetKeyConfirm"), _strings.Text("Repositories_Cancel"))
        {
            Acknowledgment = _strings.Text("Repositories_ForgetKeyAcknowledgment"),
        }).ConfigureAwait(true);
        ForgetKeyAcknowledged = answer.Acknowledged;
        if (answer.Confirmed && CanConfirmForgetKey)
        {
            await ConfirmForgetKeyAsync().ConfigureAwait(true);
        }
        else
        {
            CancelForgetKey();
        }
    }

    public void RequestForgetKey(RepositoryItem repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        PendingForgetKey = repository;
        ForgetKeyAcknowledged = false;
        var plans = PlansInto(repository);
        ForgetKeyConfirmation = plans.Length == 0
            ? _strings.Format("Repositories_ForgetKeyConfirmation", repository.Destination)
            : _strings.Format("Repositories_ForgetKeyConfirmation_Plans", repository.Destination, plans);
    }

    public void CancelForgetKey()
    {
        PendingForgetKey = null;
        ForgetKeyAcknowledged = false;
        ForgetKeyConfirmation = string.Empty;
    }

    /// <summary>Forgets the key the user confirmed and acknowledged: the service can no longer open the repository on its own.</summary>
    [RelayCommand(CanExecute = nameof(CanConfirmForgetKey))]
    public async Task ConfirmForgetKeyAsync()
    {
        if (!CanConfirmForgetKey || PendingForgetKey is not { } repository)
        {
            return;
        }

        CancelForgetKey();
        await ActAsync(async () => Updated((await Client().ForgetKeyAsync(new ForgetKeyRequest { Repository = repository.Id }).ResponseAsync.ConfigureAwait(true)).Repository))
            .ConfigureAwait(true);
    }

    [RelayCommand]
    public void StartUnlock(RepositoryItem repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        PendingUnlock = repository;
        UnlockPassword = string.Empty;
        UnlockError = string.Empty;
    }

    [RelayCommand]
    public void CancelUnlock()
    {
        PendingUnlock = null;
        UnlockPassword = string.Empty;
        UnlockError = string.Empty;
    }

    /// <summary>Stores the key of <see cref="PendingUnlock"/> again, unlocked with the password (attaching it again).</summary>
    [RelayCommand]
    public async Task<bool> ConfirmUnlockAsync()
    {
        if (PendingUnlock is not { } repository)
        {
            return false;
        }

        UnlockError = string.Empty;
        try
        {
            var reply = await Client().AddAsync(new AddRepositoryRequest { Path = repository.Info.Path, Name = repository.Name, Password = UnlockPassword })
                .ResponseAsync.ConfigureAwait(true);
            CancelUnlock();
            Updated(reply.Repository);
            return true;
        }
        catch (RpcException ex)
        {
            UnlockError = ServiceText.Of(_strings, ex);
            return false;
        }
    }

    /// <summary>Makes a new recovery key (the old one stops working) and shows it once.</summary>
    [RelayCommand]
    public async Task NewRecoveryKeyAsync(RepositoryItem repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        await ActAsync(async () =>
        {
            var reply = await Client().NewRecoveryKeyAsync(new NewRecoveryKeyRequest { Repository = repository.Id }).ResponseAsync.ConfigureAwait(true);
            RecoveryKey = new RecoveryKeyViewModel(repository.Name, reply.RecoveryKey, isNewRepository: false, _strings, _clipboard, _pickers, _printer);
        }).ConfigureAwait(true);
    }

    /// <summary>Verifies the repository's structure now.</summary>
    [RelayCommand]
    private Task Verify(RepositoryItem repository) => VerifyAsync(repository, dataSample: false);

    /// <summary>Verifies the repository's structure and a sample of its data now.</summary>
    [RelayCommand]
    private Task VerifyData(RepositoryItem repository) => VerifyAsync(repository, dataSample: true);

    /// <summary>Verifies the repository now: its structure, or with <paramref name="dataSample"/> also a sample of its data; the result shows on the item.</summary>
    public async Task VerifyAsync(RepositoryItem repository, bool dataSample)
    {
        ArgumentNullException.ThrowIfNull(repository);
        repository.IsVerifying = true;
        repository.VerifyResult = _strings.Text("Verify_Running");
        repository.VerifyProblems.Clear();
        try
        {
            VerifyReport? report = null;
            RunInfo? ended = null;
            var request = new StartVerifyRequest { Repository = repository.Id, ReadData = dataSample, ReadDataSubset = dataSample ? DataSampleShare : 0 };
            using (var call = new Contracts.Runs.RunsClient(_session.Channel).Verify(request))
            {
                while (await call.ResponseStream.MoveNext(CancellationToken.None).ConfigureAwait(true))
                {
                    switch (call.ResponseStream.Current.EventCase)
                    {
                        case RunEvent.EventOneofCase.Verify:
                            report = call.ResponseStream.Current.Verify;
                            break;
                        case RunEvent.EventOneofCase.Ended:
                            ended = call.ResponseStream.Current.Ended;
                            break;
                    }
                }
            }

            ShowVerify(repository, report, ended);
            ErrorMessage = string.Empty;
        }
        catch (RpcException ex)
        {
            repository.VerifyResult = _strings.Format("Verify_CouldNotRun", ServiceText.Of(_strings, ex));
        }
        finally
        {
            repository.IsVerifying = false;
        }
    }

    /// <summary>Stops the verify or prune in progress on <paramref name="repository"/>; a stopped verify leaves the repository unchanged.</summary>
    [RelayCommand]
    public async Task StopAsync(RepositoryItem repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        if (repository.MaintenanceRun is not { } run)
        {
            return;
        }

        await ActAsync(async () => await new Contracts.Runs.RunsClient(_session.Channel).CancelAsync(new CancelRunRequest { RunId = run.Id }).ResponseAsync.ConfigureAwait(true))
            .ConfigureAwait(true);
    }

    [RelayCommand]
    public void StartChangePassword(RepositoryItem repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        PendingChangePassword = repository;
        NewPassword = ConfirmNewPassword = PasswordError = string.Empty;
    }

    [RelayCommand]
    public void CancelChangePassword()
    {
        PendingChangePassword = null;
        NewPassword = ConfirmNewPassword = PasswordError = string.Empty;
    }

    /// <summary>Changes the password of <see cref="PendingChangePassword"/> (administrators).</summary>
    [RelayCommand]
    public async Task<bool> ConfirmChangePasswordAsync()
    {
        if (PendingChangePassword is not { } repository)
        {
            return false;
        }

        if (NewPassword != ConfirmNewPassword)
        {
            PasswordError = _strings.Text("AddRepository_PasswordsDiffer");
            return false;
        }

        try
        {
            await Client().ChangePasswordAsync(new ChangePasswordRequest { Repository = repository.Id, NewPassword = NewPassword }).ResponseAsync.ConfigureAwait(true);
            CancelChangePassword();
            return true;
        }
        catch (RpcException ex)
        {
            PasswordError = ServiceText.Of(_strings, ex);
            return false;
        }
    }

    /// <summary>"Remove": a dialog says it leaves the app only and the destination's backups stay, then removes the registration.</summary>
    [RelayCommand]
    private async Task RemoveAsync(RepositoryItem repository)
    {
        RequestRemove(repository);
        var answer = await _confirmations.AskAsync(new Confirmation(
            _strings.Format("Repositories_RemoveTitle", repository.Name), RemoveConfirmation, _strings.Text("Repositories_RemoveConfirm"), _strings.Text("Repositories_Cancel"))
        {
            Note = _strings.Text("Repositories_RemoveNote"),
        }).ConfigureAwait(true);
        if (answer.Confirmed)
        {
            await ConfirmRemoveAsync().ConfigureAwait(true);
        }
        else
        {
            CancelRemove();
        }
    }

    public void RequestRemove(RepositoryItem repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        PendingRemove = repository;
        var plans = PlansInto(repository);
        RemoveConfirmation = plans.Length == 0
            ? _strings.Text("Repositories_RemoveConfirmation")
            : _strings.Format("Repositories_RemoveConfirmation_Plans", plans);
    }

    public void CancelRemove()
    {
        PendingRemove = null;
        RemoveConfirmation = string.Empty;
    }

    /// <summary>Removes the registration the user confirmed (administrators); the destination's data is not touched.</summary>
    public async Task ConfirmRemoveAsync()
    {
        if (PendingRemove is not { } repository)
        {
            return;
        }

        CancelRemove();
        await ActAsync(async () =>
        {
            await Client().RemoveAsync(new RemoveRepositoryRequest { Repository = repository.Id }).ResponseAsync.ConfigureAwait(true);
            _maintenance.Remove(repository.Id);
            if (Repositories.FirstOrDefault(r => r.Id == repository.Id) is { } shown)
            {
                Repositories.Remove(shown);
            }
        }).ConfigureAwait(true);
    }

    /// <summary>Opens the maintenance schedule form on the schedule as the service has it now (administrators).</summary>
    [RelayCommand]
    public async Task EditMaintenanceAsync(RepositoryItem repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        await ActAsync(async () =>
        {
            var info = await Client().GetMaintenanceAsync(new GetMaintenanceRequest { Repository = repository.Id }).ResponseAsync.ConfigureAwait(true);
            Maintenance = new MaintenanceEditorViewModel(repository, info.Schedule);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    public void CloseMaintenance() => Maintenance = null;

    /// <summary>Saves the maintenance form; once the service saved it the form closes.</summary>
    [RelayCommand]
    public async Task<bool> SaveMaintenanceAsync()
    {
        if (Maintenance is not { } editor)
        {
            return false;
        }

        try
        {
            var info = await Client().SetMaintenanceAsync(new SetMaintenanceRequest { Repository = editor.Repository.Id, Schedule = editor.Schedule() })
                .ResponseAsync.ConfigureAwait(true);
            _maintenance[editor.Repository.Id] = info;
            editor.Repository.UpdateMaintenance(info, _strings);
            if (Maintenance == editor)
            {
                CloseMaintenance();
            }

            return true;
        }
        catch (RpcException ex)
        {
            editor.ErrorMessage = ServiceText.Of(_strings, ex);
            return false;
        }
    }

    private void ShowVerify(RepositoryItem repository, VerifyReport? report, RunInfo? ended)
    {
        if (report is null || report.Error.Length > 0)
        {
            repository.VerifyResult = _strings.Format("Verify_CouldNotRun", report?.Error is { Length: > 0 } error ? error : (ended is null ? string.Empty : ServiceText.ErrorOf(_strings, ended)));
            return;
        }

        foreach (var problem in report.Problems)
        {
            repository.VerifyProblems.Add(_strings.Format("Verify_ProblemLine", problem.Subject, problem.Message));
        }

        var summary = report.Summary;
        repository.VerifyResult = report.Problems.Count switch
        {
            0 when summary.PacksDataRead > 0 => _strings.Format("Verify_NoProblems_Data", summary.Packs, summary.PacksDataRead),
            0 => _strings.Format("Verify_NoProblems", summary.Packs),
            1 => _strings.Text("Verify_OneProblem"),
            var count => _strings.Format("Verify_Problems", count),
        };
    }

    private async Task ActAsync(Func<Task> act)
    {
        try
        {
            await act().ConfigureAwait(true);
            ErrorMessage = string.Empty;
        }
        catch (RpcException ex)
        {
            ErrorMessage = ServiceText.Of(_strings, ex);
        }
    }

    /// <summary>A repository was added or attached: it shows at once, with its maintenance schedule.</summary>
    private async Task AddedAsync(RepositoryInfo repository)
    {
        try
        {
            await LoadMaintenanceAsync(repository.Id).ConfigureAwait(true);
        }
        catch (RpcException)
        {
            // Shown without its schedule; the next refresh reads it.
        }

        Updated(repository);
    }

    /// <summary>Shows the repository as the service just returned it, without waiting for the feed.</summary>
    private void Updated(RepositoryInfo repository)
    {
        var current = Repositories.Select(r => r.Info).Where(r => r.Id != repository.Id).Append(repository).ToList();
        Sync(current);
    }

    /// <summary>Reads the repository's recent verify and prune runs into its item.</summary>
    private async Task LoadRecentMaintenanceAsync(string repositoryId)
    {
        var reply = await new Contracts.Runs.RunsClient(_session.Channel).ListAsync(new ListRunsRequest
        {
            Repository = repositoryId,
            Kinds = { RunKind.Verify, RunKind.Prune },
            Outcomes = { RunStatus.Succeeded, RunStatus.CompletedWithWarnings, RunStatus.Failed, RunStatus.Cancelled, RunStatus.Interrupted },
            Limit = RecentMaintenanceCount,
        }).ResponseAsync.ConfigureAwait(true);
        Repositories.FirstOrDefault(r => r.Id == repositoryId)?.UpdateRecentMaintenance(reply.Runs, _strings, DateTimeOffset.UtcNow);
    }

    private async Task LoadMaintenanceAsync(string repositoryId) =>
        _maintenance[repositoryId] = await Client().GetMaintenanceAsync(new GetMaintenanceRequest { Repository = repositoryId }).ResponseAsync.ConfigureAwait(true);

    private async void OnLiveChanged(object? sender, ServiceEvent change)
    {
        // Before any await: the estimate needs the time each progress arrived.
        var verifyMoved = TrackVerifyTimeLeft(change);

        // A new or changed registration may come with a new maintenance schedule; a new connection may know new ones.
        var schedulesToRead = change.EventCase switch
        {
            ServiceEvent.EventOneofCase.RepositoryAdded => [change.RepositoryAdded.Id],
            ServiceEvent.EventOneofCase.RepositoryChanged => [change.RepositoryChanged.Id],
            ServiceEvent.EventOneofCase.InitialState => change.InitialState.Repositories.Select(r => r.Id).Where(id => !_maintenance.ContainsKey(id)).ToList(),
            _ => new List<string>(),
        };
        foreach (var id in schedulesToRead)
        {
            try
            {
                await LoadMaintenanceAsync(id).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is RpcException or ObjectDisposedException or InvalidOperationException)
            {
                // Removed meanwhile, or the service went away: the feed tells what follows.
            }
        }

        if (change.EventCase is ServiceEvent.EventOneofCase.InitialState
            or ServiceEvent.EventOneofCase.RepositoryAdded
            or ServiceEvent.EventOneofCase.RepositoryChanged
            or ServiceEvent.EventOneofCase.RepositoryRemoved
            or ServiceEvent.EventOneofCase.RepositoryUsageChanged
            or ServiceEvent.EventOneofCase.RunStarted
            or ServiceEvent.EventOneofCase.RunEnded
            || verifyMoved)
        {
            Sync();
        }

        // A verify or prune that ended joins the repository's recent runs.
        if (change.EventCase is ServiceEvent.EventOneofCase.RunEnded && change.RunEnded is { Kind: RunKind.Verify or RunKind.Prune } ended)
        {
            try
            {
                await LoadRecentMaintenanceAsync(ended.RepositoryId).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is RpcException or ObjectDisposedException or InvalidOperationException)
            {
                // The service went away: the next refresh reads them.
            }
        }
    }

    /// <summary>
    /// Feeds each verify's progress to its time-left estimate (starting again with a new connection's state, dropping it
    /// when the run ends); returns whether <paramref name="change"/> is a verify's progress.
    /// </summary>
    private bool TrackVerifyTimeLeft(ServiceEvent change)
    {
        switch (change.EventCase)
        {
            case ServiceEvent.EventOneofCase.InitialState:
                _verifyTimeLeft.Clear();
                foreach (var active in change.InitialState.ActiveRuns)
                {
                    AddVerifyProgress(active.Progress);
                }

                return false;
            case ServiceEvent.EventOneofCase.RunProgress:
                return AddVerifyProgress(change.RunProgress);
            case ServiceEvent.EventOneofCase.RunEnded:
                _verifyTimeLeft.Remove(change.RunEnded.Id);
                return false;
            default:
                return false;
        }
    }

    private bool AddVerifyProgress(RunProgressEvent? progress)
    {
        if (progress is not { ProgressCase: RunProgressEvent.ProgressOneofCase.Verify })
        {
            return false;
        }

        if (!_verifyTimeLeft.TryGetValue(progress.RunId, out var timeLeft))
        {
            _verifyTimeLeft[progress.RunId] = timeLeft = new TimeLeft(_time);
        }

        timeLeft.Add(progress.Verify.BytesDone, progress.Verify.BytesTotal);
        return true;
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ServiceSession.Status))
        {
            return;
        }

        OnPropertyChanged(nameof(IsAdministrator));
        OnPropertyChanged(nameof(CanChangePassword));
        OnPropertyChanged(nameof(CanRemove));
        OnPropertyChanged(nameof(CanEditMaintenance));
        OnPropertyChanged(nameof(NeedsAdministrator));
        Sync(Repositories.Select(r => r.Info).ToList());
    }

    /// <summary>Shows the repositories the feed knows.</summary>
    private void Sync()
    {
        if (_session.Live.IsCurrent)
        {
            Sync([.. _session.Live.Repositories.Values]);
        }
    }

    /// <summary>Makes the list show <paramref name="repositories"/> by name, keeping (and updating) the items that stay.</summary>
    private void Sync(IReadOnlyList<RepositoryInfo> repositories)
    {
        var ordered = repositories.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var ids = ordered.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        for (var i = Repositories.Count - 1; i >= 0; i--)
        {
            if (!ids.Contains(Repositories[i].Id))
            {
                Repositories.RemoveAt(i);
            }
        }

        for (var index = 0; index < ordered.Count; index++)
        {
            var info = ordered[index];
            var at = Repositories.Select((item, position) => (item, position)).FirstOrDefault(pair => pair.item.Id == info.Id);
            var item = at.item;
            if (item is null)
            {
                item = new RepositoryItem(info, this);
                Repositories.Insert(index, item);
            }
            else if (at.position != index)
            {
                Repositories.Move(at.position, index);
            }

            item.Update(info, _session.Live.Usage.GetValueOrDefault(info.Id), IsAdministrator, _strings);
            item.UpdateMaintenance(_maintenance.GetValueOrDefault(info.Id), _strings);
            var running = _session.Live.ActiveRuns.Values
                .Where(live => live.Run.RepositoryId == info.Id && live.Run.Kind is RunKind.Verify or RunKind.Prune)
                .OrderBy(live => live.Run.StartedAt?.ToDateTimeOffset() ?? DateTimeOffset.MaxValue)
                .FirstOrDefault();
            var timeLeft = running is not null && _verifyTimeLeft.TryGetValue(running.Run.Id, out var estimate) ? estimate.Estimate() : null;
            item.UpdateMaintenanceRun(running, timeLeft, IsAdministrator, _strings);
        }
    }

    /// <summary>The names of the plans that write to <paramref name="repository"/>, for the dialogs; empty for none.</summary>
    private string PlansInto(RepositoryItem repository) => string.Join(
        _strings.Text("Repositories_PlanSeparator"),
        _session.Live.Plans.Values.Where(p => p.RepositoryId == repository.Id).Select(p => p.Definition.Name).Order(StringComparer.CurrentCultureIgnoreCase));

    private Contracts.Repositories.RepositoriesClient Client() => new(_session.Channel);
}
