using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// The "add repository" form: what <c>repo add</c> does. Create a new repository (a password, typed twice) or attach an
/// existing one (its password or its recovery key), on a local disk, an external disk or an SMB share (with the
/// share's user name and password, when it needs them). The service decides the destination kind and checks
/// everything; its refusals show on the field they are about. The setup wizard reuses it.
/// </summary>
public sealed partial class AddRepositoryViewModel : ObservableObject
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly IPickers _pickers;
    private readonly IVolumes _volumes;

    public AddRepositoryViewModel(ServiceSession session, IStrings strings, IPickers pickers, IVolumes volumes)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(pickers);
        ArgumentNullException.ThrowIfNull(volumes);
        _session = session;
        _strings = strings;
        _pickers = pickers;
        _volumes = volumes;
    }

    /// <summary>The connected drives, each with its free space and whether it is too small or already holds a repository of this PC.</summary>
    public ObservableCollection<DriveChoice> Drives { get; } = [];

    /// <summary>Reads the connected drives (off the UI thread: it touches each drive).</summary>
    [RelayCommand]
    public async Task RefreshDrivesAsync()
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

        _volumesRead = volumes;
        ShowDrives();
    }

    /// <summary>Lists <see cref="_volumesRead"/> as drive choices, flagged against what the repositories and <see cref="NeededBytes"/> are now.</summary>
    private void ShowDrives()
    {
        var repositories = _session.Live.Repositories.Values.Select(repository => repository.Path).ToList();
        Drives.ReplaceWith(_volumesRead
            .OrderBy(volume => volume.Root, StringComparer.OrdinalIgnoreCase)
            .Select(volume => new DriveChoice(volume, repositories.FirstOrDefault(path => DriveChoice.IsOn(path, volume.Root)), NeededBytes, _strings)));
    }

    /// <summary>The drive the new repository goes on; <see langword="null"/> for none (a share, or a folder picked by hand).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryKind))]
    public partial DriveChoice? SelectedDrive { get; set; }

    /// <summary>The location is a network share (true) or a disk connected to this PC (false).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseDisk))]
    public partial bool UseShare { get; set; }

    public bool UseDisk
    {
        get => !UseShare;
        set => UseShare = !value;
    }

    /// <summary>Create a new repository (true) or attach one the destination already holds (false).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AttachExisting))]
    [NotifyPropertyChangedFor(nameof(SummaryContents))]
    [NotifyPropertyChangedFor(nameof(ConnectToFound))]
    [NotifyPropertyChangedFor(nameof(CreateBesideFound))]
    public partial bool CreateNew { get; set; } = true;

    public bool AttachExisting
    {
        get => !CreateNew;
        set => CreateNew = !value;
    }

    /// <summary>The destination folder: a local path (D:\Backups) or a share path (\\nas\backups\pc).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShare))]
    [NotifyPropertyChangedFor(nameof(SummaryLocation))]
    [NotifyPropertyChangedFor(nameof(SummaryKind))]
    [NotifyPropertyChangedFor(nameof(ConnectToFound))]
    [NotifyPropertyChangedFor(nameof(CreateBesideFound))]
    public partial string Path { get; set; } = string.Empty;

    /// <summary>The name to register it under; empty for the folder's name.</summary>
    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Password { get; set; } = string.Empty;

    /// <summary>The new repository's password again.</summary>
    [ObservableProperty]
    public partial string ConfirmPassword { get; set; } = string.Empty;

    /// <summary>Attach with the recovery key instead of the password.</summary>
    [ObservableProperty]
    public partial bool UseRecoveryKey { get; set; }

    [ObservableProperty]
    public partial string RecoveryKey { get; set; } = string.Empty;

    /// <summary>The account the service connects the share with; empty for the computer account.</summary>
    [ObservableProperty]
    public partial string ShareUserName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SharePassword { get; set; } = string.Empty;

    /// <summary>Whether the destination is a share, so the share's credentials apply.</summary>
    public bool IsShare => Path.Trim().StartsWith(@"\\", StringComparison.Ordinal);

    [ObservableProperty]
    public partial string PathError { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string PasswordError { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string ShareError { get; private set; } = string.Empty;

    /// <summary>Why saving failed, when it is not about one field.</summary>
    [ObservableProperty]
    public partial string ErrorMessage { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSaving { get; private set; }

    /// <summary>Whether the last save was refused because the destination already holds a repository (to attach instead).</summary>
    [ObservableProperty]
    public partial bool DestinationHoldsRepository { get; private set; }

    /// <summary>The summary beside the form: where the repository goes, or that no location is chosen yet.</summary>
    public string SummaryLocation => Path.Trim().Length > 0 ? Path.Trim() : _strings.Text("AddRepository_Summary_NoLocation");

    /// <summary>The summary: the destination's kind (removable disk, disk in this PC, network share); empty before a location is chosen.</summary>
    public string SummaryKind =>
        Path.Trim().Length == 0 ? string.Empty
        : IsShare ? _strings.Text("Repositories_Kind_Smb")
        : SelectedDrive is { } drive && DriveChoice.IsOn(Path.Trim(), drive.Root) ? drive.KindText
        : _strings.Text("Repositories_Kind_Local");

    /// <summary>The summary: a new, empty repository or the existing one.</summary>
    public string SummaryContents => _strings.Text(CreateNew ? "AddRepository_Summary_New" : "AddRepository_Summary_Existing");

    /// <summary>A drive was chosen: the repository goes in its ShadowBackup folder, named after the drive unless the user named it. A drive that already holds a repository of this PC is not taken.</summary>
    partial void OnSelectedDriveChanged(DriveChoice? oldValue, DriveChoice? newValue)
    {
        if (newValue is null)
        {
            return;
        }

        if (!newValue.IsSelectable)
        {
            SelectedDrive = oldValue;
            return;
        }

        Path = System.IO.Path.Combine(newValue.Root, SetupWizardViewModel.DestinationFolderName);
        if (Name.Trim().Length == 0 || string.Equals(Name, oldValue?.Label, StringComparison.Ordinal))
        {
            Name = newValue.Label;
        }
    }

    /// <summary>Switching between a disk and a share starts the location over.</summary>
    partial void OnUseShareChanged(bool value)
    {
        SelectedDrive = null;
        Path = string.Empty;
    }

    /// <summary>
    /// Where the last save found a repository already (the destination held one); empty when none was found. The
    /// user then connects to it or creates a new repository beside it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFoundRepository))]
    [NotifyPropertyChangedFor(nameof(FoundRepositoryText))]
    [NotifyPropertyChangedFor(nameof(CreateBesideText))]
    [NotifyPropertyChangedFor(nameof(ConnectToFound))]
    [NotifyPropertyChangedFor(nameof(CreateBesideFound))]
    public partial string FoundRepositoryPath { get; private set; } = string.Empty;

    public bool HasFoundRepository => FoundRepositoryPath.Length > 0;

    /// <summary>
    /// "{path} holds a repository: created {month year}, {n} snapshots, last written {date}." when the destination check
    /// read the repository, else "{path} already holds a repository."; empty when none was found.
    /// </summary>
    public string FoundRepositoryText =>
        !HasFoundRepository ? string.Empty
        : _found is { RepositoryCreated: { } created } found && string.Equals(_foundCheckedPath, FoundRepositoryPath, StringComparison.OrdinalIgnoreCase)
            ? FoundDetails(FoundRepositoryPath, created.ToDateTimeOffset(), found.SnapshotCount, found.LastWritten?.ToDateTimeOffset())
        : _strings.Format("AddRepository_FoundText", FoundRepositoryPath);

    private string FoundDetails(string path, DateTimeOffset created, int snapshots, DateTimeOffset? lastWritten)
    {
        var month = TimeText.MonthYear(TimeZoneInfo.ConvertTime(created, TimeZoneInfo.Local));
        return (snapshots, lastWritten) switch
        {
            (0, _) or (_, null) => _strings.Format("AddRepository_FoundDetails_NoSnapshots", path, month),
            (1, { } written) => _strings.Format("AddRepository_FoundDetails_OneSnapshot", path, month, TimeText.Local(written, TimeZoneInfo.Local)),
            (_, { } written) => _strings.Format("AddRepository_FoundDetails", path, month, snapshots, TimeText.Local(written, TimeZoneInfo.Local)),
        };
    }

    /// <summary>Where "Create a new repository beside it" puts the new one, in words.</summary>
    public string CreateBesideText => HasFoundRepository ? _strings.Format("AddRepository_CreateBesideNote", _besidePath) : string.Empty;

    /// <summary>"Connect to this repository": attach the repository found, with its password or recovery key.</summary>
    public bool ConnectToFound
    {
        get => HasFoundRepository && !CreateNew && string.Equals(Path.Trim(), FoundRepositoryPath, StringComparison.OrdinalIgnoreCase);
        set
        {
            if (value && HasFoundRepository)
            {
                Path = FoundRepositoryPath;
                CreateNew = false;
                PathError = string.Empty;
            }
        }
    }

    /// <summary>"Create a new repository beside it": a new, empty repository in the next free sibling folder; the one found is not touched.</summary>
    public bool CreateBesideFound
    {
        get => HasFoundRepository && CreateNew && string.Equals(Path.Trim(), _besidePath, StringComparison.OrdinalIgnoreCase);
        set
        {
            if (value && HasFoundRepository)
            {
                Path = _besidePath;
                CreateNew = true;
                PathError = string.Empty;
            }
        }
    }

    private string _besidePath = string.Empty;

    /// <summary>Choosing another location forgets the repository found at the old one, and checks the new one.</summary>
    partial void OnPathChanged(string value)
    {
        ClearConnectionResult();
        ClearCheck();
        var path = value.Trim();
        if (HasFoundRepository
            && !string.Equals(path, FoundRepositoryPath, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(path, _besidePath, StringComparison.OrdinalIgnoreCase))
        {
            FoundRepositoryPath = string.Empty;
        }

        _ = CheckSoonAsync(path);
    }

    /// <summary>How long a typed location must stay the same before it is checked.</summary>
    private static readonly TimeSpan CheckDelay = TimeSpan.FromMilliseconds(300);

    private int _checks;
    private CheckDestinationReply? _found;
    private string _foundCheckedPath = string.Empty;
    private long? _freeBytes;

    /// <summary>The drives <see cref="RefreshDrivesAsync"/> read last; empty before.</summary>
    private IReadOnlyList<Volume> _volumesRead = [];

    /// <summary>What the folders to back up hold, when known (the setup wizard measures them); the destination is too small below it. Unknown: <see cref="DriveChoice.SmallDriveFloorBytes"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TooSmallText))]
    public partial long? NeededBytes { get; set; }

    /// <summary>"{path} holds other files. A new repository needs an empty folder."; empty unless the destination check found files that are not a repository.</summary>
    [ObservableProperty]
    public partial string OtherFilesText { get; private set; } = string.Empty;

    /// <summary>"Too small: only {free} free..." when the destination check found less free space than a first backup needs; empty otherwise.</summary>
    public string TooSmallText => _freeBytes is { } free ? DriveChoice.TooSmallText(free, NeededBytes, _strings) : string.Empty;

    /// <summary>The drive cards are flagged against the new size too.</summary>
    partial void OnNeededBytesChanged(long? value) => ShowDrives();

    /// <summary>Runs the destination check on <paramref name="path"/> once it has stayed chosen for <see cref="CheckDelay"/>.</summary>
    private async Task CheckSoonAsync(string path)
    {
        var check = ++_checks;
        if (path.Length == 0 || !System.IO.Path.IsPathFullyQualified(path))
        {
            return;
        }

        try
        {
            await Task.Delay(CheckDelay).ConfigureAwait(true);
            if (check != _checks)
            {
                return; // Another location was chosen meanwhile.
            }

            var reply = await new Repositories.RepositoriesClient(_session.Channel).CheckDestinationAsync(CheckRequest(path)).ResponseAsync.ConfigureAwait(true);
            ShowCheck(path, reply);
        }
        catch (RpcException)
        {
            // The check only informs; saving reports any problem with the destination.
        }
        catch (ObjectDisposedException)
        {
            // The service connection closed.
        }
    }

    private CheckDestinationRequest CheckRequest(string path)
    {
        var request = new CheckDestinationRequest { Path = path };
        if (IsShare && ShareUserName.Trim().Length > 0)
        {
            request.ShareCredential = new ShareCredential { UserName = ShareUserName.Trim(), Password = SharePassword };
        }

        return request;
    }

    /// <summary>Shows what the destination check found at <paramref name="path"/>, unless another location was chosen since.</summary>
    private void ShowCheck(string path, CheckDestinationReply reply)
    {
        if (!string.Equals(path, Path.Trim(), StringComparison.OrdinalIgnoreCase) || !reply.Reachable)
        {
            return;
        }

        _freeBytes = reply.TotalBytes > 0 ? reply.FreeBytes : null;
        OnPropertyChanged(nameof(TooSmallText));
        OtherFilesText = reply.Contents == DestinationContents.OtherFiles ? _strings.Format("AddRepository_OtherFiles", path) : string.Empty;
        if (reply.Contents == DestinationContents.Repository)
        {
            _found = reply;
            _foundCheckedPath = path;
            _besidePath = BesidePathOf(path);
            if (string.Equals(FoundRepositoryPath, path, StringComparison.OrdinalIgnoreCase))
            {
                OnPropertyChanged(nameof(FoundRepositoryText));
                OnPropertyChanged(nameof(CreateBesideText));
            }
            else
            {
                FoundRepositoryPath = path;
            }
        }
    }

    private void ClearCheck()
    {
        _freeBytes = null;
        OnPropertyChanged(nameof(TooSmallText));
        OtherFilesText = string.Empty;
    }

    /// <summary>The first of <c>{path}-2</c>, <c>{path}-3</c>... that is not a folder already (on a share, <c>{path}-2</c>: a share is not probed from the UI thread).</summary>
    private static string BesidePathOf(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return $"{trimmed}-2";
        }

        for (var n = 2; ; n++)
        {
            var candidate = $"{trimmed}-{n}";
            if (!Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>What "Test connection" found: "Connected", or the plain reason the destination cannot be reached; empty before a test, or once the location or share account changes.</summary>
    [ObservableProperty]
    public partial string ConnectionResult { get; private set; } = string.Empty;

    /// <summary>Whether the last "Test connection" reached the destination.</summary>
    [ObservableProperty]
    public partial bool IsConnected { get; private set; }

    /// <summary>"Test connection": the destination check, which reaches the destination as adding the repository would, and changes nothing.</summary>
    [RelayCommand]
    public async Task TestConnectionAsync()
    {
        ClearConnectionResult();
        PathError = ShareError = ErrorMessage = string.Empty;
        if (Path.Trim().Length == 0)
        {
            PathError = _strings.Text("AddRepository_PathMissing");
            return;
        }

        var path = Path.Trim();
        try
        {
            var reply = await new Repositories.RepositoriesClient(_session.Channel).CheckDestinationAsync(CheckRequest(path)).ResponseAsync.ConfigureAwait(true);
            ShowCheck(path, reply);
            IsConnected = reply.Reachable;
            ConnectionResult = reply.Reachable
                ? _strings.Text("AddRepository_Connected")
                : ServiceText.Localize(_strings, reply.Code, reply.Args, reply.Message);
        }
        catch (RpcException ex)
        {
            Show(ex);
        }
    }

    private void ClearConnectionResult()
    {
        ConnectionResult = string.Empty;
        IsConnected = false;
    }

    partial void OnShareUserNameChanged(string value) => ClearConnectionResult();

    partial void OnSharePasswordChanged(string value) => ClearConnectionResult();

    /// <summary>Picks the destination folder.</summary>
    [RelayCommand]
    public async Task BrowseAsync()
    {
        if (await _pickers.PickFolderAsync().ConfigureAwait(true) is { } folder)
        {
            Path = folder;
        }
    }

    /// <summary>Asks the service to add the repository; the reply (with a new repository's recovery key), or <see langword="null"/> when it refused.</summary>
    public async Task<AddRepositoryReply?> SaveAsync()
    {
        PathError = PasswordError = ShareError = ErrorMessage = string.Empty;
        DestinationHoldsRepository = false;
        if (Path.Trim().Length == 0)
        {
            PathError = _strings.Text("AddRepository_PathMissing");
            return null;
        }

        if (CreateNew && Password != ConfirmPassword)
        {
            PasswordError = _strings.Text("AddRepository_PasswordsDiffer");
            return null;
        }

        var request = new AddRepositoryRequest { Path = Path.Trim(), Name = Name.Trim(), Init = CreateNew };
        if (!CreateNew && UseRecoveryKey)
        {
            request.RecoveryKey = RecoveryKey.Trim();
        }
        else
        {
            request.Password = Password;
        }

        if (IsShare && ShareUserName.Trim().Length > 0)
        {
            request.ShareCredential = new ShareCredential { UserName = ShareUserName.Trim(), Password = SharePassword };
        }

        IsSaving = true;
        try
        {
            return await new Repositories.RepositoriesClient(_session.Channel).AddAsync(request).ResponseAsync.ConfigureAwait(true);
        }
        catch (RpcException ex)
        {
            Show(ex);
            return null;
        }
        finally
        {
            IsSaving = false;
        }
    }

    /// <summary>Shows a refusal on the field it is about: a wrong password or key, the share, or the destination.</summary>
    private void Show(RpcException refusal)
    {
        // Which field it is about comes from the service's English text; the user sees it in their language.
        var english = refusal.Status.Detail;
        var message = ServiceText.Of(_strings, refusal);
        if (FieldViolationTrailer.Of(refusal).Any(violation => violation.Field == RepositoryFields.Init))
        {
            DestinationHoldsRepository = true;
            PathError = message;
            _besidePath = BesidePathOf(Path.Trim());
            FoundRepositoryPath = Path.Trim();
        }
        else if (refusal.StatusCode == StatusCode.Unauthenticated
            || refusal.StatusCode == StatusCode.InvalidArgument && english.Contains("password", StringComparison.OrdinalIgnoreCase)
            || refusal.StatusCode == StatusCode.InvalidArgument && english.Contains("recovery", StringComparison.OrdinalIgnoreCase))
        {
            PasswordError = message;
        }
        else if (IsShare && english.Contains("credential", StringComparison.OrdinalIgnoreCase))
        {
            ShareError = message;
        }
        else if (refusal.StatusCode is StatusCode.InvalidArgument or StatusCode.PermissionDenied or StatusCode.FailedPrecondition)
        {
            PathError = message;
        }
        else
        {
            ErrorMessage = message;
        }
    }
}
