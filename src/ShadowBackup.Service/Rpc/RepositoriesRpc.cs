using System.Net;
using System.Security.Cryptography;
using System.Security.Principal;

using Google.Protobuf.WellKnownTypes;

using Grpc.Core;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Feed;
using ShadowBackup.Service.Index;
using ShadowBackup.Service.Runs;
using ShadowBackup.Service.Scheduling;
using ShadowBackup.Service.State;
using ShadowBackup.Service.Usage;
using ShadowBackup.Storage;
using ShadowBackup.Windows;

using DestinationKind = ShadowBackup.Service.State.DestinationKind;

namespace ShadowBackup.Service.Rpc;

/// <summary><c>Repositories</c>: register repositories with the service, which then holds their key DPAPI-protected.</summary>
internal sealed partial class RepositoriesRpc(
    StateDbContext db,
    KeyProtector protector,
    RegisteredRepositories registered,
    RunCoordinator coordinator,
    PlanScheduler scheduler,
    ServiceEvents events,
    SnapshotIndexer indexer,
    RepositoryUsageMonitor usage,
    IDestinationSpace space,
    TimeProvider time,
    ILogger<RepositoriesRpc> logger) : Repositories.RepositoriesBase
{
    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task<AddRepositoryReply> Add(AddRepositoryRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var cancellationToken = context.CancellationToken;

        var path = request.Path.Trim();
        if (path.Length == 0 || !Path.IsPathFullyQualified(path))
        {
            throw Invalid(@"Give the destination as a fully qualified path, for example D:\Backups or \\nas\backups\pc.");
        }

        var kind = DestinationKindOf(path);
        if (request.ShareCredential is { } share && (kind != DestinationKind.Smb || share.UserName.Length == 0))
        {
            throw Invalid(kind == DestinationKind.Smb
                ? "A share credential needs a user name."
                : @"A share credential applies only to an SMB destination (a UNC path such as \\nas\backups\pc).");
        }

        var credential = UnlockCredential(request);
        var name = request.Name.Trim() is { Length: > 0 } given ? given : DefaultName(path);
        if (request.Init && await NameTakenAsync(name, cancellationToken).ConfigureAwait(false))
        {
            throw NameTaken(name);
        }

        var shareCredential = request.ShareCredential is { } s
            ? new NetworkCredential(s.UserName, s.Password)
            : await StoredShareCredentialAsync(kind, path, cancellationToken).ConfigureAwait(false);
        try
        {
            var backend = RegisteredRepositories.ConnectBackend(path, shareCredential);
            try
            {
                // A local destination is created or read as the caller, so nobody can make the LocalSystem service
                // write a repository where they could not write, or read one they could not read (ADR 0008).
                using var repository = await AsCallerAsync(kind, caller, () => request.Init
                    ? Repository.InitAsync(backend, credential, cancellationToken)
                    : Repository.OpenAsync(backend, credential, cancellationToken)).ConfigureAwait(false);

                var reply = await RegisterAsync(repository, name, kind, path, request.ShareCredential, caller, cancellationToken).ConfigureAwait(false);
                if (repository.InitialRecoveryKey is { } recoveryKey)
                {
                    reply.RecoveryKey = recoveryKey.ToDisplayString();
                }

                LogRegistered(logger, repository.Id, reply.Repository.Name, path, caller.Sid.Value, request.Init);
                indexer.Request(repository.Id);
                return reply;
            }
            finally
            {
                (backend as IDisposable)?.Dispose();
            }
        }
        catch (Exception ex) when (ToRpcException(ex, path) is { } failure)
        {
            throw failure;
        }
    }

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task<CheckDestinationReply> CheckDestination(CheckDestinationRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var path = request.Path.Trim();
        if (path.Length == 0 || !Path.IsPathFullyQualified(path))
        {
            throw Invalid(@"Give the destination as a fully qualified path, for example D:\Backups or \\nas\backups\pc.");
        }

        var kind = DestinationKindOf(path);
        if (request.ShareCredential is { } share && (kind != DestinationKind.Smb || share.UserName.Length == 0))
        {
            throw Invalid(kind == DestinationKind.Smb
                ? "A share credential needs a user name."
                : @"A share credential applies only to an SMB destination (a UNC path such as \\nas\backups\pc).");
        }

        try
        {
            if (kind == DestinationKind.Smb)
            {
                // Reached as the service, as Add reaches it: the given credential, the stored one, or the computer account.
                var shareCredential = request.ShareCredential is { } s
                    ? new NetworkCredential(s.UserName, s.Password)
                    : await StoredShareCredentialAsync(kind, path, context.CancellationToken).ConfigureAwait(false);
                using var backend = SmbStorageBackend.Connect(path, shareCredential);
                return Inspect(path);
            }

            // As the caller, as Add reads or creates a local destination (ADR 0008).
            return WindowsIdentity.RunImpersonated(caller.Identity.AccessToken, () => Inspect(path));
        }
        catch (Exception ex) when (Unreachable(ex, path) is { } reply)
        {
            return reply;
        }
    }

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task<ListRepositoriesReply> List(ListRepositoriesRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var registrations = await db.Repositories.AsNoTracking().ToListAsync(context.CancellationToken).ConfigureAwait(false);
        var reply = new ListRepositoriesReply();
        reply.Repositories.AddRange(registrations.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(ToInfo));
        return reply;
    }

    [AuthorizeCaller(CallerRequirement.Administrator, Action = "Removing a repository")]
    public override async Task<RemoveRepositoryReply> Remove(RemoveRepositoryRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var registration = await FindAsync(request.Repository, context.CancellationToken).ConfigureAwait(false);

        db.Repositories.Remove(registration);
        await db.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);

        var callerSid = Caller.Of(context).Sid.Value;
        LogRemoved(logger, registration.Id, registration.Name, callerSid);
        events.RepositoryRemoved(registration);
        indexer.Request(registration.Id);
        return new RemoveRepositoryReply { Repository = ToInfo(registration) };
    }

    [AuthorizeCaller(CallerRequirement.OwnerOfResource)]
    public override async Task<ForgetKeyReply> ForgetKey(ForgetKeyRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var registration = await FindAsync(request.Repository, context.CancellationToken).ConfigureAwait(false);
        caller.DemandOwnerOrAdministrator(registration.OwnerSid, OwnedResource.Repository, registration.Name);

        registration.ProtectedMasterKey = null;
        await db.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);

        LogKeyForgotten(logger, registration.Id, registration.Name, caller.Sid.Value);
        events.RepositoryChanged(registration);
        return new ForgetKeyReply { Repository = ToInfo(registration) };
    }

    [AuthorizeCaller(CallerRequirement.Administrator, Action = "Changing a repository's password")]
    public override async Task<ChangePasswordReply> ChangePassword(ChangePasswordRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (request.NewPassword.Length == 0)
        {
            throw Invalid("The new password must not be empty.").WithCode(ServiceMessageCodes.NewPasswordEmpty);
        }

        var caller = Caller.Of(context);
        var registration = await FindAsync(request.Repository, context.CancellationToken).ConfigureAwait(false);
        await RunToEndAsync(
            RunKindValue.ChangePassword, registration, caller, MaintenanceRuns.ChangePassword(Credential.FromPassword(request.NewPassword)), context.CancellationToken)
            .ConfigureAwait(false);

        LogPasswordChanged(logger, registration.Id, registration.Name, caller.Sid.Value);
        return new ChangePasswordReply();
    }

    [AuthorizeCaller(CallerRequirement.OwnerOfResource)]
    public override async Task<NewRecoveryKeyReply> NewRecoveryKey(NewRecoveryKeyRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var registration = await FindAsync(request.Repository, context.CancellationToken).ConfigureAwait(false);
        caller.DemandOwnerOrAdministrator(registration.OwnerSid, OwnedResource.Repository, registration.Name);

        RecoveryKey? recoveryKey = null;
        await RunToEndAsync(
            RunKindValue.NewRecoveryKey, registration, caller, MaintenanceRuns.NewRecoveryKey(generated => recoveryKey = generated), context.CancellationToken)
            .ConfigureAwait(false);

        LogRecoveryKeyRotated(logger, registration.Id, registration.Name, caller.Sid.Value);
        return new NewRecoveryKeyReply { RecoveryKey = recoveryKey!.ToDisplayString() };
    }

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task<MaintenanceInfo> GetMaintenance(GetMaintenanceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var registration = await FindAsync(request.Repository, context.CancellationToken).ConfigureAwait(false);
        var schedule = await db.MaintenanceSchedules.AsNoTracking().SingleOrDefaultAsync(m => m.RepositoryId == registration.Id, context.CancellationToken)
            .ConfigureAwait(false) ?? MaintenanceScheduler.Default(registration);
        return ToInfo(registration, schedule);
    }

    [AuthorizeCaller(CallerRequirement.Administrator, Action = "Changing a repository's maintenance schedule")]
    public override async Task<MaintenanceInfo> SetMaintenance(SetMaintenanceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var given = request.Schedule ?? throw Invalid("Give the maintenance schedule.");
        if (given.DataVerifyPercent is < 1 or > 100)
        {
            throw Invalid("The share of packs a data verify reads must be from 1 to 100 percent.");
        }

        const uint MaxDays = 3650;
        if (given.PruneEveryDays > MaxDays || given.VerifyEveryDays > MaxDays || given.DataVerifyEveryDays > MaxDays)
        {
            throw Invalid($"A maintenance interval must be at most {MaxDays} days.");
        }

        var registration = await FindAsync(request.Repository, context.CancellationToken).ConfigureAwait(false);
        var schedule = await MaintenanceScheduler.GetOrAddAsync(db, registration, context.CancellationToken).ConfigureAwait(false);

        // The intervals keep counting from the last run: a shorter one can make maintenance due at once.
        schedule.PruneEveryDays = given.PruneEveryDays == 0 ? null : (int)given.PruneEveryDays;
        schedule.VerifyEveryDays = given.VerifyEveryDays == 0 ? null : (int)given.VerifyEveryDays;
        schedule.DataVerifyEveryDays = given.DataVerifyEveryDays == 0 ? null : (int)given.DataVerifyEveryDays;
        schedule.DataVerifyPercent = (int)given.DataVerifyPercent;
        schedule.NotOnBattery = given.NotOnBattery;
        await db.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);
        scheduler.Wake();

        var callerSid = Caller.Of(context).Sid.Value;
        LogMaintenanceChanged(logger, registration.Id, registration.Name, callerSid);
        events.RepositoryChanged(registration);
        return ToInfo(registration, schedule);
    }

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task<RepositoryUsage> GetUsage(GetRepositoryUsageRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var registration = await FindAsync(request.Repository, context.CancellationToken).ConfigureAwait(false);
        return usage.UsageOf(registration.Id, Caller.Of(context).OwnerFilter);
    }

    /// <summary>
    /// Runs a key change as a run of the service, so it is recorded in run history, and waits for it to end. A run that
    /// did not succeed is refused with its recorded error.
    /// </summary>
    private async Task RunToEndAsync(RunKindValue kind, RepositoryRegistration registration, Caller caller, RunWork work, CancellationToken cancellationToken)
    {
        RunHandle run;
        try
        {
            run = await coordinator.StartRunAsync(new RunStart(kind, registration, caller.Sid.Value, TimeSpan.Zero), work, cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceStoppingException ex)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, ex.Message));
        }

        var finished = await run.Ended.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (finished.Run.Status != RunStatusValue.Succeeded)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, finished.Run.Error ?? $"The run ended {finished.Run.Status}."));
        }
    }

    /// <summary>
    /// The share credential stored with a registration of <paramref name="path"/>, for an add that gives none: attaching
    /// or unlocking a repository on a share connects the way its registration does (the caller still needs its password).
    /// </summary>
    private async Task<NetworkCredential?> StoredShareCredentialAsync(DestinationKind kind, string path, CancellationToken cancellationToken)
    {
        if (kind != DestinationKind.Smb)
        {
            return null;
        }

        var withCredential = await db.Repositories.AsNoTracking()
            .Where(r => r.ProtectedShareCredential != null)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var wanted = path.TrimEnd('\\');
        return withCredential.FirstOrDefault(r => string.Equals(r.Path.TrimEnd('\\'), wanted, StringComparison.OrdinalIgnoreCase)) is { } registration
            ? registered.ShareCredentialOf(registration)
            : null;
    }

    /// <summary>
    /// Stores the key of an opened repository: a new registration, or (when it is already registered) its key and
    /// share credential stored again.
    /// </summary>
    private async Task<AddRepositoryReply> RegisterAsync(
        Repository repository, string name, DestinationKind kind, string path, ShareCredential? share, Caller caller, CancellationToken cancellationToken)
    {
        var masterKey = repository.ExportMasterKey();
        byte[] protectedKey;
        try
        {
            protectedKey = protector.Protect(masterKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
        }

        var protectedShare = share is null ? null : protector.ProtectShareCredential(share.UserName, share.Password);
        var existing = await db.Repositories.FindAsync([repository.Id], cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            existing.ProtectedMasterKey = protectedKey;
            existing.ProtectedShareCredential = protectedShare ?? existing.ProtectedShareCredential;
            RegisteredRepositories.CaptureVolume(existing);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            events.RepositoryChanged(existing);
            return new AddRepositoryReply { Repository = ToInfo(existing), AlreadyRegistered = true };
        }

        if (await NameTakenAsync(name, cancellationToken).ConfigureAwait(false))
        {
            throw NameTaken(name);
        }

        var registration = new RepositoryRegistration
        {
            Id = repository.Id,
            Name = name,
            DestinationKind = kind,
            Path = path,
            ProtectedMasterKey = protectedKey,
            ProtectedShareCredential = protectedShare,
            OwnerSid = caller.Sid.Value,
            AddedAt = time.GetUtcNow(),
        };

        // The drive-connect trigger recognizes the disk by its volume GUID, never by its drive letter.
        RegisteredRepositories.CaptureVolume(registration);
        db.Repositories.Add(registration);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        events.RepositoryAdded(registration);
        return new AddRepositoryReply { Repository = ToInfo(registration) };
    }

    private Task<bool> NameTakenAsync(string name, CancellationToken cancellationToken) =>
        db.Repositories.AnyAsync(r => r.Name == name, cancellationToken);

    private async Task<RepositoryRegistration> FindAsync(string nameOrId, CancellationToken cancellationToken) =>
        await registered.FindAsync(nameOrId, cancellationToken).ConfigureAwait(false)
        ?? throw Refusals.RepositoryNotRegistered(nameOrId);

    private static Task<Repository> AsCallerAsync(DestinationKind kind, Caller caller, Func<Task<Repository>> open) =>
        kind == DestinationKind.Smb
            // A share is reached as the service (the stored credential or the computer account), never as the caller.
            ? open()
            : WindowsIdentity.RunImpersonatedAsync(caller.Identity.AccessToken, open);

    private static Credential UnlockCredential(AddRepositoryRequest request)
    {
        switch (request.UnlockCase)
        {
            case AddRepositoryRequest.UnlockOneofCase.Password when request.Password.Length > 0:
                return Credential.FromPassword(request.Password);
            case AddRepositoryRequest.UnlockOneofCase.RecoveryKey when request.Init:
                throw Invalid("A new repository needs a password.").WithCode(ServiceMessageCodes.NewRepositoryNeedsPassword);
            case AddRepositoryRequest.UnlockOneofCase.RecoveryKey:
                try
                {
                    return Credential.FromRecoveryKey(request.RecoveryKey);
                }
                catch (FormatException ex)
                {
                    throw Invalid(ex.Message);
                }

            default:
                throw request.Init
                    ? Invalid("A new repository needs a password.").WithCode(ServiceMessageCodes.NewRepositoryNeedsPassword)
                    : Invalid("Give the repository's password or recovery key.").WithCode(ServiceMessageCodes.NeedsPasswordOrRecoveryKey);
        }
    }

    private static DestinationKind DestinationKindOf(string path)
    {
        if (SmbStorageBackend.IsUncPath(path))
        {
            return DestinationKind.Smb;
        }

        try
        {
            return new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Removable ? DestinationKind.External : DestinationKind.Local;
        }
        catch (ArgumentException)
        {
            return DestinationKind.Local;
        }
    }

    /// <summary>The destination folder's name; for a drive root, its letter.</summary>
    private static string DefaultName(string path)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        return name.Length > 0 ? name : path.TrimEnd('\\', ':');
    }

    /// <summary>The status a client sees for an expected failure of opening or changing a repository.</summary>
    private static RpcException? ToRpcException(Exception exception, string path) => exception switch
    {
        RpcException => null,
        RepositoryException { Error: RepositoryError.WrongCredential } ex => new RpcException(new Status(StatusCode.Unauthenticated, ex.Message))
            .WithCode(ex.Message.Contains("recovery", StringComparison.Ordinal) ? ServiceMessageCodes.WrongRecoveryKey : ServiceMessageCodes.WrongPassword),
        RepositoryException { Error: RepositoryError.AlreadyARepository } ex => FieldViolationTrailer.Refusal(
            StatusCode.FailedPrecondition, ex.Message, Refusals.Violation(RepositoryFields.Init, ex.Message, ServiceMessageCodes.AlreadyARepository))
            .WithCode(ServiceMessageCodes.AlreadyARepository),
        RepositoryException ex => new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message)),
        StorageConnectionException ex => new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message)),
        StoredKeyMissingException ex => new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message)),
        CryptographicException => ErrorDetailTrailer.Refusal(
            StatusCode.FailedPrecondition,
            ServiceMessageCodes.StoredKeyUnusableHere,
            "The stored key cannot be unprotected on this machine (the state was copied from another machine or the key store was replaced). Add the repository again with its password."),
        UnauthorizedAccessException => ErrorDetailTrailer.Refusal(
            StatusCode.PermissionDenied, ServiceMessageCodes.DestinationAccessDenied, $"Permission denied: your account cannot access {path}.", path),
        DirectoryNotFoundException => ErrorDetailTrailer.Refusal(
            StatusCode.FailedPrecondition, ServiceMessageCodes.DestinationMissing, $"The destination {path} does not exist.", path),
        _ => null,
    };

    /// <summary>
    /// The destination folder when it exists, else its parent (where adding a repository creates it); <see langword="null"/>
    /// for a root that does not exist.
    /// </summary>
    private static string? ExistingFolderOrParent(string path) =>
        Directory.Exists(path) ? path : Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));

    /// <summary>
    /// Lists the destination folder, or, when it does not exist yet, its parent (adding a repository creates the
    /// folder there). Reads only.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">Neither the folder nor its parent exists.</exception>
    private static void ProbeFolder(string path)
    {
        var folder = ExistingFolderOrParent(path);
        if (folder is null || !Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"The destination {path} does not exist.");
        }

        using var entries = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
        _ = entries.MoveNext();
    }

    /// <summary>
    /// The destination check's answer for a destination that can be reached: what it holds, read without a password,
    /// and the space of its disk or share. Reads only.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">Neither the folder nor its parent exists.</exception>
    private CheckDestinationReply Inspect(string path)
    {
        ProbeFolder(path);
        var contents = DestinationInspector.Inspect(path);
        var reply = new CheckDestinationReply
        {
            Reachable = true,
            Contents = contents.Kind switch
            {
                DestinationContentsKind.Repository => Contracts.DestinationContents.Repository,
                DestinationContentsKind.OtherFiles => Contracts.DestinationContents.OtherFiles,
                _ => Contracts.DestinationContents.EmptyOrMissing,
            },
            SnapshotCount = contents.SnapshotCount,
            RepositoryCreated = contents.RepositoryCreated is { } created ? Timestamp.FromDateTimeOffset(created) : null,
            LastWritten = contents.LastWritten is { } written ? Timestamp.FromDateTimeOffset(written) : null,
        };

        // A missing folder's disk is its parent's.
        var measured = ExistingFolderOrParent(path);
        if (measured is not null && space.Measure(measured) is { } found)
        {
            reply.FreeBytes = found.FreeBytes;
            reply.TotalBytes = found.TotalBytes;
        }

        return reply;
    }

    /// <summary>The destination check's answer for an expected failure to reach <paramref name="path"/>.</summary>
    private static CheckDestinationReply? Unreachable(Exception exception, string path) => exception switch
    {
        StorageCredentialsRejectedException ex => Unreached(ServiceMessageCodes.DestinationCredentialsRejected, ex.Message, path),
        StorageException ex => Unreached(ServiceMessageCodes.DestinationUnreachable, ex.Message, path),
        UnauthorizedAccessException => Unreached(ServiceMessageCodes.DestinationAccessDenied, $"Permission denied: your account cannot access {path}.", path),
        DirectoryNotFoundException => Unreached(ServiceMessageCodes.DestinationMissing, $"The destination {path} does not exist.", path),
        IOException ex => Unreached(ServiceMessageCodes.DestinationUnreachable, ex.Message, path),
        _ => null,
    };

    private static CheckDestinationReply Unreached(string code, string message, string path) =>
        new() { Reachable = false, Code = code, Args = { path }, Message = message };

    private static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));

    private static RpcException NameTaken(string name) => new(new Status(
        StatusCode.AlreadyExists, $"A repository named '{name}' is already registered. Choose another name with --name."));

    internal static RepositoryInfo ToInfo(RepositoryRegistration registration) => new()
    {
        Id = registration.Id.ToString("D"),
        Name = registration.Name,
        DestinationKind = registration.DestinationKind switch
        {
            DestinationKind.Local => Contracts.DestinationKind.Local,
            DestinationKind.External => Contracts.DestinationKind.External,
            DestinationKind.Smb => Contracts.DestinationKind.Smb,
            _ => Contracts.DestinationKind.Unspecified,
        },
        Path = registration.Path,
        KeyStored = registration.ProtectedMasterKey is not null,
        HasShareCredential = registration.ProtectedShareCredential is not null,
        OwnerSid = registration.OwnerSid,
    };

    private static MaintenanceInfo ToInfo(RepositoryRegistration registration, MaintenanceScheduleRecord schedule) =>
        new()
        {
            Repository = ToInfo(registration),
            Schedule = new MaintenanceSchedule
            {
                PruneEveryDays = (uint)(schedule.PruneEveryDays ?? 0),
                VerifyEveryDays = (uint)(schedule.VerifyEveryDays ?? 0),
                DataVerifyEveryDays = (uint)(schedule.DataVerifyEveryDays ?? 0),
                DataVerifyPercent = (uint)schedule.DataVerifyPercent,
                NotOnBattery = schedule.NotOnBattery,
            },
            NextPruneAt = ToTimestamp(MaintenanceScheduler.NextPrune(schedule)),
            NextVerifyAt = ToTimestamp(MaintenanceScheduler.NextVerify(schedule)),
            NextDataVerifyAt = ToTimestamp(MaintenanceScheduler.NextDataVerify(schedule)),
            WaitingForConditions = schedule.WaitingSince is not null,
        };

    private static Timestamp? ToTimestamp(DateTimeOffset? time) => time is { } value ? Timestamp.FromDateTimeOffset(value) : null;

    [LoggerMessage(Level = LogLevel.Information, Message = "Changed the maintenance schedule of repository {RepositoryId} ({Name}) for {CallerSid}")]
    private static partial void LogMaintenanceChanged(ILogger logger, Guid repositoryId, string name, string callerSid);

    [LoggerMessage(Level = LogLevel.Information, Message = "Registered repository {RepositoryId} as {Name} at {Path} for {CallerSid} (created: {Created})")]
    private static partial void LogRegistered(ILogger logger, Guid repositoryId, string name, string path, string callerSid, bool created);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed repository {RepositoryId} ({Name}) for {CallerSid}; its data was kept")]
    private static partial void LogRemoved(ILogger logger, Guid repositoryId, string name, string callerSid);

    [LoggerMessage(Level = LogLevel.Information, Message = "Forgot the stored key of repository {RepositoryId} ({Name}) for {CallerSid}")]
    private static partial void LogKeyForgotten(ILogger logger, Guid repositoryId, string name, string callerSid);

    [LoggerMessage(Level = LogLevel.Information, Message = "Changed the password of repository {RepositoryId} ({Name}) for {CallerSid}")]
    private static partial void LogPasswordChanged(ILogger logger, Guid repositoryId, string name, string callerSid);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rotated the recovery key of repository {RepositoryId} ({Name}) for {CallerSid}")]
    private static partial void LogRecoveryKeyRotated(ILogger logger, Guid repositoryId, string name, string callerSid);
}
