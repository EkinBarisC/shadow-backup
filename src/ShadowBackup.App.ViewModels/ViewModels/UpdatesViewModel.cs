using System.ComponentModel;
using System.Globalization;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// Settings' Updates section: the installed version, the last update check and its error, "Check now", the newer
/// release on offer with its release notes, "Update now", and the PC-wide update check switch (administrators only).
/// </summary>
public sealed partial class UpdatesViewModel : ObservableObject, IDisposable
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly IConfirmations _confirmations;
    private readonly IInstallerLauncher _installer;
    private CancellationTokenSource? _download;
    private bool _showing;

    public UpdatesViewModel(ServiceSession session, IStrings strings, IConfirmations confirmations, IInstallerLauncher installer)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(confirmations);
        ArgumentNullException.ThrowIfNull(installer);
        _session = session;
        _strings = strings;
        _confirmations = confirmations;
        _installer = installer;
        _session.PropertyChanged += OnSessionChanged;
        _session.Live.Changed += OnLiveChanged;
        Refresh();
    }

    /// <summary>Stops following the session, and stops a download in progress.</summary>
    public void Dispose()
    {
        _session.PropertyChanged -= OnSessionChanged;
        _session.Live.Changed -= OnLiveChanged;
        _download?.Cancel();
        IsUpdatePending = false;
    }

    /// <summary>The version of Shadow Backup the service runs; "Unknown" while it is not reached.</summary>
    [ObservableProperty]
    public partial string InstalledVersion { get; private set; } = string.Empty;

    /// <summary>When the service last checked for updates, that it is checking, that it never did, or that checking is off.</summary>
    [ObservableProperty]
    public partial string LastCheck { get; private set; } = string.Empty;

    /// <summary>Why the last update check failed; empty when it did not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateError))]
    public partial string UpdateError { get; private set; } = string.Empty;

    public bool HasUpdateError => UpdateError.Length > 0;

    /// <summary>"Version X.Y.Z is available"; empty when no update is offered.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAvailableUpdate))]
    [NotifyCanExecuteChangedFor(nameof(UpdateNowCommand))]
    public partial string AvailableUpdate { get; private set; } = string.Empty;

    public bool HasAvailableUpdate => AvailableUpdate.Length > 0;

    /// <summary>The offered release's page with its release notes; <see langword="null"/> when none is offered.</summary>
    [ObservableProperty]
    public partial Uri? ReleaseNotesUrl { get; private set; }

    /// <summary>Why the last "Check now" or change of the switch was refused; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCheckNowError))]
    public partial string CheckNowError { get; private set; } = string.Empty;

    public bool HasCheckNowError => CheckNowError.Length > 0;

    /// <summary>
    /// Whether the service checks for updates (for the whole PC). Changing it asks the service, which only an
    /// administrator may (<see cref="CanChangeUpdateCheck"/>); a refused change goes back.
    /// </summary>
    [ObservableProperty]
    public partial bool UpdateCheckEnabled { get; set; } = true;

    /// <summary>Whether this user may turn the update check on or off (an administrator to the service).</summary>
    [ObservableProperty]
    public partial bool CanChangeUpdateCheck { get; private set; }

    /// <summary>Why a standard user cannot change the switch; empty for an administrator or while the service is not reached.</summary>
    [ObservableProperty]
    public partial string UpdateCheckAdministratorNote { get; private set; } = string.Empty;

    partial void OnUpdateCheckEnabledChanged(bool value)
    {
        if (!_showing)
        {
            _ = SetUpdateCheckEnabledAsync(value);
        }
    }

    /// <summary>Whether "Update now" is downloading the update (its progress shows, and it can be cancelled).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateNowCommand))]
    [NotifyPropertyChangedFor(nameof(CanCancelUpdate))]
    public partial bool IsDownloading { get; private set; }

    /// <summary>
    /// Whether the user chose "Update when it finishes": the update starts once no run is in progress. Kept in memory
    /// only; <see cref="CancelUpdateCommand"/>, "Cancel" in the dialog and leaving the app clear it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCancelUpdate))]
    public partial bool IsUpdatePending { get; private set; }

    /// <summary>Whether there is something for <see cref="CancelUpdateCommand"/> to stop: a download, or an update waiting for runs to end.</summary>
    public bool CanCancelUpdate => IsDownloading || IsUpdatePending;

    /// <summary>How much of the update is downloaded, 0 to 100.</summary>
    [ObservableProperty]
    public partial double DownloadPercent { get; private set; }

    /// <summary>"768 KB of 80.5 MB"; empty while nothing is downloaded.</summary>
    [ObservableProperty]
    public partial string DownloadProgressText { get; private set; } = string.Empty;

    /// <summary>Why "Update now" failed (the download, or its checksum); empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateNowError))]
    public partial string UpdateNowError { get; private set; } = string.Empty;

    public bool HasUpdateNowError => UpdateNowError.Length > 0;

    /// <summary>That the installer runs, and that the app will close and start again; empty before.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateNowStatus))]
    public partial string UpdateNowStatus { get; private set; } = string.Empty;

    public bool HasUpdateNowStatus => UpdateNowStatus.Length > 0;

    /// <summary>
    /// "Update now". While runs are in progress it first names them (stopping the service ends them Interrupted) and
    /// offers "Update when it finishes" (<see cref="IsUpdatePending"/>), "Update now" and "Cancel". Then it has the
    /// service download and verify the MSI (with progress; <see cref="CancelUpdateCommand"/> stops it), and starts
    /// msiexec elevated on the service's verified file, logging beside it. A cancelled UAC prompt changes nothing; the
    /// MSI's Restart Manager closes this app and starts it again, and the session finds the new service.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanUpdateNow))]
    private async Task UpdateNowAsync()
    {
        UpdateNowError = string.Empty;
        UpdateNowStatus = string.Empty;
        IsUpdatePending = false;
        List<LiveRun> runs = [.. _session.Live.ActiveRuns.Values];
        if (runs.Count > 0)
        {
            switch ((await _confirmations.AskAsync(RunsInProgress(runs))).Choice)
            {
                case ConfirmationChoice.Confirm:
                    IsUpdatePending = true;
                    UpdateNowStatus = _strings.Text("Settings_UpdateNow_Pending");
                    StartWhenIdle();
                    return;
                case ConfirmationChoice.Cancel:
                    return;
                default:
                    break;
            }
        }

        await InstallAsync();
    }

    /// <summary>The dialog for "Update now" while <paramref name="runs"/> are in progress: one run by name and, when known, its percent.</summary>
    private Confirmation RunsInProgress(List<LiveRun> runs)
    {
        var update = _strings.Text("Settings_UpdateNow_RunsConfirm");
        var cancel = _strings.Text("Settings_UpdateNow_RunsCancel");
        if (runs.Count > 1)
        {
            return new Confirmation(
                _strings.Format("Settings_UpdateNow_RunsTitle", runs.Count),
                _strings.Text("Settings_UpdateNow_Runs"),
                _strings.Text("Settings_UpdateNow_WhenTheyFinish"),
                cancel)
            {
                Alternative = update,
                Default = ConfirmationChoice.Confirm,
            };
        }

        var (run, progress) = runs[0];
        var title = run is { Kind: RunKind.Backup, PlanName.Length: > 0 }
            ? _strings.Format("Settings_UpdateNow_PlanRunTitle", run.PlanName)
            : _strings.Format("Settings_UpdateNow_RunTitle", HomeRunItem.TitleOf(run, _strings));

        // A restore knows its total from the start; a backup once its sources are counted, and then it reads the
        // percent and time left as Home does (the same formula, and the live state's one estimator per run).
        double? percent = null;
        var text = _strings.Text("Settings_UpdateNow_OneRun");
        if (progress is { ProgressCase: RunProgressEvent.ProgressOneofCase.Restore } && RunPercent.Of(progress.Restore) is { } done)
        {
            percent = 100 * done;
            text = _strings.Format("Settings_UpdateNow_Percent", Math.Floor(percent.Value)) + " " + text;
        }
        else if (progress is { ProgressCase: RunProgressEvent.ProgressOneofCase.Backup } && RunPercent.Of(progress.Backup) is { } fraction)
        {
            percent = Math.Floor(fraction * 100);
            var left = TimeLeftText.Of(_strings, _session.Live.TimeLeftOf(run.Id));
            text = (left.Length > 0
                ? _strings.Format("Settings_UpdateNow_BackupPercentTimeLeft", percent.Value, left)
                : _strings.Format("Settings_UpdateNow_BackupPercent", percent.Value)) + " " + text;
        }

        return new Confirmation(title, text, _strings.Text("Settings_UpdateNow_WhenItFinishes"), cancel)
        {
            Alternative = update,
            Default = ConfirmationChoice.Confirm,
            Progress = percent,
        };
    }

    /// <summary>Starts the pending update when the live state has no run in progress (and still offers it).</summary>
    private void StartWhenIdle()
    {
        if (!IsUpdatePending || !_session.Live.IsCurrent || _session.Live.ActiveRuns.Count > 0)
        {
            return;
        }

        IsUpdatePending = false;
        UpdateNowStatus = string.Empty;
        if (HasAvailableUpdate && !IsDownloading)
        {
            _ = InstallAsync();
        }
    }

    /// <summary>Downloads the offered update and starts its installer.</summary>
    private async Task InstallAsync()
    {
        var (path, version) = await DownloadAsync();
        if (path is null)
        {
            return;
        }

        var log = Path.Join(
            Path.GetDirectoryName(path),
            string.Create(CultureInfo.InvariantCulture, $"install-{version}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log"));
        if (_installer.StartElevated(path, log))
        {
            UpdateNowStatus = _strings.Format("Settings_UpdateNow_Installing", version);
        }
    }

    private bool CanUpdateNow() => HasAvailableUpdate && !IsDownloading;

    /// <summary>Stops "Update now"'s download, or forgets an update waiting for runs to end.</summary>
    [RelayCommand]
    private void CancelUpdate()
    {
        if (IsUpdatePending)
        {
            IsUpdatePending = false;
            UpdateNowStatus = string.Empty;
        }

        _download?.Cancel();
    }

    /// <summary>The service's verified MSI and its version; no path when the download failed or was cancelled.</summary>
    private async Task<(string? Path, string Version)> DownloadAsync()
    {
        using var cancel = new CancellationTokenSource();
        _download = cancel;
        IsDownloading = true;
        string? path = null;
        var version = string.Empty;
        try
        {
            using var call = new Updates.UpdatesClient(_session.Channel).Download(new DownloadUpdateRequest(), cancellationToken: cancel.Token);
            while (await call.ResponseStream.MoveNext(cancel.Token))
            {
                var progress = call.ResponseStream.Current;
                version = progress.Version;
                if (progress.VerifiedPath.Length > 0)
                {
                    path = progress.VerifiedPath;
                }
                else if (progress.TotalBytes > 0)
                {
                    DownloadPercent = 100.0 * progress.BytesReceived / progress.TotalBytes;
                    DownloadProgressText = _strings.Format(
                        "Settings_UpdateNow_Progress", SizeText.Of(_strings, progress.BytesReceived), SizeText.Of(_strings, progress.TotalBytes));
                }
            }
        }
        catch (Exception ex) when (cancel.IsCancellationRequested && ex is RpcException or OperationCanceledException)
        {
            // The user cancelled: the update stays on offer.
            path = null;
        }
        catch (RpcException ex)
        {
            UpdateNowError = ServiceText.Of(_strings, ex);
            path = null;
        }
        finally
        {
            _download = null;
            IsDownloading = false;
            DownloadPercent = 0;
            DownloadProgressText = string.Empty;
        }

        return (path, version);
    }

    /// <summary>Asks the service to check for updates now, and shows the result.</summary>
    [RelayCommand]
    private async Task CheckNowAsync()
    {
        CheckNowError = string.Empty;
        try
        {
            Show(await new Updates.UpdatesClient(_session.Channel).CheckNowAsync(new CheckForUpdatesRequest()));
        }
        catch (RpcException ex)
        {
            CheckNowError = ServiceText.Of(_strings, ex);
        }
    }

    private async Task SetUpdateCheckEnabledAsync(bool enabled)
    {
        CheckNowError = string.Empty;
        try
        {
            Show(await new Updates.UpdatesClient(_session.Channel).SetEnabledAsync(new SetUpdateCheckEnabledRequest { Enabled = enabled }));
        }
        catch (RpcException ex)
        {
            CheckNowError = ServiceText.Of(_strings, ex);
            Show(_session.Live.Update);
        }
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void OnLiveChanged(object? sender, ServiceEvent e)
    {
        if (e.EventCase is ServiceEvent.EventOneofCase.InitialState or ServiceEvent.EventOneofCase.UpdateStatusChanged)
        {
            Show(_session.Live.Update);
        }

        if (e.EventCase is ServiceEvent.EventOneofCase.InitialState or ServiceEvent.EventOneofCase.RunEnded)
        {
            StartWhenIdle();
        }
    }

    /// <summary>Shows <paramref name="status"/>; <see langword="null"/>: nothing is known.</summary>
    private void Show(UpdateStatus? status)
    {
        InstalledVersion = status?.RunningVersion is { Length: > 0 } running ? running : _session.Status?.Version ?? _strings.Text("Settings_Unknown");
        LastCheck = status switch
        {
            null => _strings.Text("Settings_Unknown"),
            { Enabled: false } => _strings.Text("Settings_Update_Off"),
            { Checking: true } => _strings.Text("Settings_Update_Checking"),
            { LastCheckedAt: { } at } => _strings.Format("Settings_Update_LastChecked", TimeText.Local(at, TimeZoneInfo.Local)),
            _ => _strings.Text("Settings_Update_NeverChecked"),
        };
        UpdateError = status is { Enabled: true, LastError.Length: > 0 }
            ? ServiceText.Localize(_strings, status.LastErrorCode, status.LastErrorArgs, status.LastError)
            : string.Empty;
        var offer = UpdateInfo.Offer(status, _strings);
        AvailableUpdate = offer?.Text ?? string.Empty;
        ReleaseNotesUrl = offer?.ReleaseNotesUrl;
        if (status is not null)
        {
            // The service's state, not the user's change: nothing to ask it.
            var showing = _showing;
            _showing = true;
            try
            {
                UpdateCheckEnabled = status.Enabled;
            }
            finally
            {
                _showing = showing;
            }
        }
    }

    private void Refresh()
    {
        var isAdministrator = _session.Status?.CallerIsAdministrator;
        CanChangeUpdateCheck = isAdministrator == true;
        UpdateCheckAdministratorNote = isAdministrator == false ? _strings.Text("Settings_Update_AdministratorNote") : string.Empty;
        Show(_session.Live.IsCurrent ? _session.Live.Update : null);
    }
}
