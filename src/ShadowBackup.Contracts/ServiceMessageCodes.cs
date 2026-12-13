using System.Reflection;

using Grpc.Core;

namespace ShadowBackup.Contracts;

/// <summary>
/// The stable codes the service puts beside its English messages: on a run's warnings (<see cref="RunWarning.Code"/>),
/// on a run's error (<see cref="RunInfo.ErrorCode"/>), on a refusal (<see cref="ErrorDetailTrailer"/>) and on a field's
/// error (<see cref="FieldViolation.Code"/>). A client shows a code it knows in its user's language, filled with the
/// message's args, and the English message for any other (a newer service's). A code never changes meaning. The CLI
/// shows the English messages.
/// </summary>
public static class ServiceMessageCodes
{
    // Warnings the engine records (WarningCodes in ShadowBackup.Core, which uses the same values).
    public const string CannotListFolder = "CannotListFolder";
    public const string CannotReadFile = "CannotReadFile";
    public const string CannotReadLink = "CannotReadLink";
    public const string CannotReadDescriptor = "CannotReadDescriptor";
    public const string CannotReadStreams = "CannotReadStreams";
    public const string SkippedCloudFile = "SkippedCloudFile";
    public const string SkippedEncryptedFile = "SkippedEncryptedFile";
    public const string SkippedReparsePoint = "SkippedReparsePoint";
    public const string SkippedStreamName = "SkippedStreamName";
    public const string ParentTreeDamaged = "ParentTreeDamaged";
    public const string FolderNotReadable = "FolderNotReadable";
    public const string FileNotReadable = "FileNotReadable";
    public const string FolderNotRestored = "FolderNotRestored";
    public const string UnknownTypeNotRestored = "UnknownTypeNotRestored";
    public const string LinkInTheWay = "LinkInTheWay";
    public const string CannotRecreateJunction = "CannotRecreateJunction";
    public const string CannotRecreateSymlink = "CannotRecreateSymlink";
    public const string TimestampsNotRestored = "TimestampsNotRestored";
    public const string UnknownMetadataNotRestored = "UnknownMetadataNotRestored";
    public const string SecurityNotRestored = "SecurityNotRestored";
    public const string StreamNotRestored = "StreamNotRestored";
    public const string FileInTheWay = "FileInTheWay";
    public const string FolderInTheWay = "FolderInTheWay";
    public const string NotRestored = "NotRestored";
    public const string FileInUse = "FileInUse";
    public const string LockNotReleased = "LockNotReleased";
    public const string ReadLiveNotLocal = "ReadLiveNotLocal";
    public const string ReadLive = "ReadLive";

    /// <summary>A plan's run that waits for idle started without waiting: no tray app reported for its owner.</summary>
    public const string NoIdleReporter = "NoIdleReporter";

    // A run's error: why it was Skipped, Interrupted or Failed.

    /// <summary>A plan's run waits for AC power.</summary>
    public const string PlanOnBattery = "PlanOnBattery";

    /// <summary>A plan's run waits for its repository's disk. Args: the repository.</summary>
    public const string DriveNotConnected = "DriveNotConnected";

    /// <summary>Maintenance waits for AC power.</summary>
    public const string MaintenanceOnBattery = "MaintenanceOnBattery";

    /// <summary>The service stopped mid-run and could not end it cleanly (found at its next start).</summary>
    public const string InterruptedUncleanly = "InterruptedUncleanly";

    /// <summary>The service stopped mid-backup.</summary>
    public const string BackupInterrupted = "BackupInterrupted";

    /// <summary>The service stopped mid-restore.</summary>
    public const string RestoreInterrupted = "RestoreInterrupted";

    /// <summary>The service stopped mid-run (maintenance, keys).</summary>
    public const string RunInterrupted = "RunInterrupted";

    /// <summary>A run failed unexpectedly. Args: the error.</summary>
    public const string UnexpectedError = "UnexpectedError";

    /// <summary>A restore left out damaged files. Args: how many.</summary>
    public const string RestoreDamagedFiles = "RestoreDamagedFiles";

    /// <summary>A repository's stored key cannot be unprotected on this PC. Args: the repository.</summary>
    public const string StoredKeyUnusable = "StoredKeyUnusable";

    /// <summary>A verify found damage. Args: how many problems.</summary>
    public const string VerifyFoundProblems = "VerifyFoundProblems";

    // More about what started a run (RunInfo.TriggerDetailsCode).

    /// <summary>A scheduled run waited for idle as long as its plan allows and started anyway. Args: the minutes it waited.</summary>
    public const string WaitedForIdleLongest = "WaitedForIdleLongest";

    // Why the last Update check failed (UpdateStatus.LastErrorCode).

    /// <summary>GitHub could not be reached (offline, a proxy, a timeout). Args: the error.</summary>
    public const string UpdateFeedUnreachable = "UpdateFeedUnreachable";

    /// <summary>GitHub refused for now: its rate limit. Args: the HTTP status ("HTTP 403").</summary>
    public const string UpdateFeedRateLimited = "UpdateFeedRateLimited";

    /// <summary>GitHub answered with an error. Args: the HTTP status ("HTTP 500").</summary>
    public const string UpdateFeedRefused = "UpdateFeedRefused";

    /// <summary>GitHub's answer could not be read. Args: what was wrong.</summary>
    public const string UpdateFeedMalformed = "UpdateFeedMalformed";

    // Refusals and field errors.

    /// <summary>Checking for updates was refused: an administrator turned the update check off.</summary>
    public const string UpdateCheckDisabled = "UpdateCheckDisabled";

    /// <summary>"Check now" was refused: the last one was less than a minute ago.</summary>
    public const string UpdateCheckTooSoon = "UpdateCheckTooSoon";

    /// <summary>"Update now" was refused: no newer release is on offer.</summary>
    public const string UpdateNotAvailable = "UpdateNotAvailable";

    /// <summary>The downloaded update did not match the release's SHA256SUMS and was deleted. Args: the MSI's name.</summary>
    public const string UpdateChecksumMismatch = "UpdateChecksumMismatch";

    /// <summary>The update could not be downloaded. Args: the error.</summary>
    public const string UpdateDownloadFailed = "UpdateDownloadFailed";

    /// <summary>Args: the repository name given.</summary>
    public const string RepositoryNotRegistered = "RepositoryNotRegistered";

    /// <summary>Args: the plan name.</summary>
    public const string PlanNameTaken = "PlanNameTaken";

    public const string PlanNeedsName = "PlanNeedsName";

    public const string PlanNeedsSources = "PlanNeedsSources";

    /// <summary>Args: the source.</summary>
    public const string SourceNotFullyQualified = "SourceNotFullyQualified";

    public const string OneDriveConnectTrigger = "OneDriveConnectTrigger";

    /// <summary>Args: the repository.</summary>
    public const string DriveConnectNeedsLocalDisk = "DriveConnectNeedsLocalDisk";

    /// <summary>Args: the repository.</summary>
    public const string DriveConnectNeedsDisk = "DriveConnectNeedsDisk";

    /// <summary>Args: the source.</summary>
    public const string SourceNotReadable = "SourceNotReadable";

    /// <summary>A plan's source, or a backup's (also a run's error: ErrorCodes in ShadowBackup.Core). Args: the source.</summary>
    public const string SourceMissing = "SourceMissing";

    /// <summary>Some sources cannot be read or do not exist (each one's error is on its field).</summary>
    public const string PlanSourcesInvalid = "PlanSourcesInvalid";

    /// <summary>Args: the plan.</summary>
    public const string PlanOfAnotherAccount = "PlanOfAnotherAccount";

    /// <summary>Only its owner or an administrator may act on the plan. Args: the plan.</summary>
    public const string PlanOwnedByAnotherAccount = "PlanOwnedByAnotherAccount";

    /// <summary>Only its owner or an administrator may act on the repository. Args: the repository.</summary>
    public const string RepositoryOwnedByAnotherAccount = "RepositoryOwnedByAnotherAccount";

    /// <summary>Only its owner or an administrator may act on the run. Args: the run's short ID.</summary>
    public const string RunOwnedByAnotherAccount = "RunOwnedByAnotherAccount";

    /// <summary>Only its owner or an administrator may use the snapshot. Args: the snapshot's short ID.</summary>
    public const string SnapshotOwnedByAnotherAccount = "SnapshotOwnedByAnotherAccount";

    /// <summary>Only an administrator may use a snapshot without an owner. Args: the snapshot's short ID.</summary>
    public const string SnapshotWithoutOwner = "SnapshotWithoutOwner";

    /// <summary>A plan's idle time is over the longest. Args: the longest, in hours.</summary>
    public const string IdleTimeTooLong = "IdleTimeTooLong";

    /// <summary>A plan's longest wait for idle is over the limit. Args: the limit, in days.</summary>
    public const string IdleWaitTooLong = "IdleWaitTooLong";

    public const string SearchNeedsQuery = "SearchNeedsQuery";

    public const string FileHistoryNeedsPath = "FileHistoryNeedsPath";

    public const string WrongPassword = "WrongPassword";

    public const string WrongRecoveryKey = "WrongRecoveryKey";

    public const string AlreadyARepository = "AlreadyARepository";

    public const string StoredKeyUnusableHere = "StoredKeyUnusableHere";

    /// <summary>Args: the destination.</summary>
    public const string DestinationAccessDenied = "DestinationAccessDenied";

    /// <summary>Args: the destination.</summary>
    public const string DestinationMissing = "DestinationMissing";

    /// <summary>The destination check: the share refused the credential (or the computer account). Args: the destination.</summary>
    public const string DestinationCredentialsRejected = "DestinationCredentialsRejected";

    /// <summary>The destination check: the server or share cannot be reached. Args: the destination.</summary>
    public const string DestinationUnreachable = "DestinationUnreachable";

    public const string NewRepositoryNeedsPassword = "NewRepositoryNeedsPassword";

    public const string NeedsPasswordOrRecoveryKey = "NeedsPasswordOrRecoveryKey";

    public const string NewPasswordEmpty = "NewPasswordEmpty";

    /// <summary>Every code above: what a client of this version knows.</summary>
    public static IReadOnlySet<string> All { get; } = typeof(ServiceMessageCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.IsLiteral)
        .Select(field => (string)field.GetRawConstantValue()!)
        .ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// The code of a refusal (<see cref="ErrorDetail"/>), carried in a binary trailer beside the English status message, so a
/// client shows the refusal in its user's language.
/// </summary>
public static class ErrorDetailTrailer
{
    public const string Key = "shadowbackup-error-bin";

    /// <summary>A refusal with <paramref name="status"/>, English <paramref name="message"/>, its <paramref name="code"/> and the values it names.</summary>
    public static RpcException Refusal(StatusCode status, string code, string message, params string[] args) =>
        new(new Status(status, message), With(new Metadata(), code, args));

    /// <summary>Adds the trailer for <paramref name="code"/> to <paramref name="trailers"/>.</summary>
    public static Metadata With(Metadata trailers, string code, params string[] args)
    {
        ArgumentNullException.ThrowIfNull(trailers);
        var detail = new ErrorDetail { Code = code };
        detail.Args.AddRange(args);
        trailers.Add(Key, Google.Protobuf.MessageExtensions.ToByteArray(detail));
        return trailers;
    }

    /// <summary>The code <paramref name="exception"/> carries; <see langword="null"/> when it carries none.</summary>
    public static ErrorDetail? Of(RpcException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var entry = exception.Trailers.Get(Key);
        return entry is { IsBinary: true } ? ErrorDetail.Parser.ParseFrom(entry.ValueBytes) : null;
    }
}
