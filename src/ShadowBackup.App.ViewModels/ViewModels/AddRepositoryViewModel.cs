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

    public AddRepositoryViewModel(ServiceSession session, IStrings strings, IPickers pickers)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(pickers);
        _session = session;
        _strings = strings;
        _pickers = pickers;
    }

    /// <summary>Create a new repository (true) or attach one the destination already holds (false).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AttachExisting))]
    public partial bool CreateNew { get; set; } = true;

    public bool AttachExisting
    {
        get => !CreateNew;
        set => CreateNew = !value;
    }

    /// <summary>The destination folder: a local path (D:\Backups) or a share path (\\nas\backups\pc).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShare))]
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
