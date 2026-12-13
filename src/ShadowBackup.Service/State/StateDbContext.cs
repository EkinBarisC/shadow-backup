using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

using ShadowBackup.Service.Updates;

namespace ShadowBackup.Service.State;

/// <summary>
/// The service's local state (ADR 0012): SQLite at <see cref="ServiceSettings.DatabasePath"/>, evolved only through the
/// migrations in <c>State/Migrations</c>. The repository stays the source of truth for snapshots; nothing about
/// repository contents is kept here.
/// </summary>
internal sealed class StateDbContext(DbContextOptions<StateDbContext> options) : DbContext(options)
{
    public DbSet<RepositoryRegistration> Repositories => Set<RepositoryRegistration>();

    public DbSet<RunRecord> Runs => Set<RunRecord>();

    public DbSet<RunWarningRecord> RunWarnings => Set<RunWarningRecord>();

    public DbSet<PlanRecord> Plans => Set<PlanRecord>();

    public DbSet<PlanTriggerRecord> PlanTriggers => Set<PlanTriggerRecord>();

    public DbSet<PlanScheduleRecord> PlanSchedules => Set<PlanScheduleRecord>();

    public DbSet<MaintenanceScheduleRecord> MaintenanceSchedules => Set<MaintenanceScheduleRecord>();

    public DbSet<SettingRecord> Settings => Set<SettingRecord>();

    public DbSet<UpdateCheckRecord> UpdateCheck => Set<UpdateCheckRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var repository = modelBuilder.Entity<RepositoryRegistration>();
        repository.ToTable("Repositories");
        repository.HasKey(r => r.Id);
        repository.Property(r => r.Id).ValueGeneratedNever();
        repository.Property(r => r.Name).IsRequired().UseCollation("NOCASE");
        repository.HasIndex(r => r.Name).IsUnique();
        repository.Property(r => r.DestinationKind).IsRequired();
        repository.Property(r => r.Path).IsRequired();
        repository.Property(r => r.OwnerSid).IsRequired();
        repository.Property(r => r.AddedAt).IsRequired();

        // Run times are stored as numbers so SQLite can order by them (it cannot order DateTimeOffset text).
        var run = modelBuilder.Entity<RunRecord>();
        run.ToTable("Runs");
        run.HasKey(r => r.Id);
        run.Property(r => r.Id).ValueGeneratedNever();
        run.Property(r => r.Trigger).IsRequired();
        run.Property(r => r.OwnerSid).IsRequired();
        run.Property(r => r.RepositoryName).IsRequired();
        run.Property(r => r.StartedAt).HasConversion(new DateTimeOffsetToBinaryConverter());
        run.Property(r => r.EndedAt).HasConversion(new DateTimeOffsetToBinaryConverter());
        run.HasIndex(r => r.StartedAt);
        run.HasIndex(r => r.Status);

        var warning = modelBuilder.Entity<RunWarningRecord>();
        warning.ToTable("RunWarnings");
        warning.HasKey(w => w.Id);
        warning.Property(w => w.Message).IsRequired();
        warning.HasOne<RunRecord>().WithMany().HasForeignKey(w => w.RunId).OnDelete(DeleteBehavior.Cascade);
        warning.HasIndex(w => new { w.RunId, w.Sequence }).IsUnique();

        run.HasIndex(r => r.PlanId);

        // A plan's name is unique among its owner's plans; different owners may use the same name.
        var plan = modelBuilder.Entity<PlanRecord>();
        plan.ToTable("Plans");
        plan.HasKey(p => p.Id);
        plan.Property(p => p.Id).ValueGeneratedNever();
        plan.Property(p => p.OwnerSid).IsRequired();
        plan.Property(p => p.Name).IsRequired().UseCollation("NOCASE");
        plan.HasIndex(p => new { p.OwnerSid, p.Name }).IsUnique();
        plan.Property(p => p.CreatedAt).HasConversion(new DateTimeOffsetToBinaryConverter());
        plan.HasMany(p => p.Triggers).WithOne().HasForeignKey(t => t.PlanId).OnDelete(DeleteBehavior.Cascade);

        var trigger = modelBuilder.Entity<PlanTriggerRecord>();
        trigger.ToTable("PlanTriggers");
        trigger.HasKey(t => t.Id);
        trigger.HasIndex(t => new { t.PlanId, t.Sequence }).IsUnique();

        var schedule = modelBuilder.Entity<PlanScheduleRecord>();
        schedule.ToTable("PlanSchedules");
        schedule.HasKey(s => s.PlanId);
        schedule.HasOne<PlanRecord>().WithOne().HasForeignKey<PlanScheduleRecord>(s => s.PlanId).OnDelete(DeleteBehavior.Cascade);
        schedule.Property(s => s.LastDueAt).HasConversion(new DateTimeOffsetToBinaryConverter());
        schedule.Property(s => s.NextDueAt).HasConversion(new DateTimeOffsetToBinaryConverter());
        schedule.Property(s => s.WaitingSince).HasConversion(new DateTimeOffsetToBinaryConverter());

        var maintenance = modelBuilder.Entity<MaintenanceScheduleRecord>();
        maintenance.ToTable("MaintenanceSchedules");
        maintenance.HasKey(m => m.RepositoryId);
        maintenance.HasOne<RepositoryRegistration>().WithOne().HasForeignKey<MaintenanceScheduleRecord>(m => m.RepositoryId).OnDelete(DeleteBehavior.Cascade);
        maintenance.Property(m => m.LastPruneAt).HasConversion(new DateTimeOffsetToBinaryConverter());
        maintenance.Property(m => m.LastVerifyAt).HasConversion(new DateTimeOffsetToBinaryConverter());
        maintenance.Property(m => m.LastDataVerifyAt).HasConversion(new DateTimeOffsetToBinaryConverter());
        maintenance.Property(m => m.WaitingSince).HasConversion(new DateTimeOffsetToBinaryConverter());

        var setting = modelBuilder.Entity<SettingRecord>();
        setting.ToTable("Settings");
        setting.HasKey(s => s.Key);
        setting.Property(s => s.Value).IsRequired();

        var update = modelBuilder.Entity<UpdateCheckRecord>();
        update.ToTable("UpdateCheck");
        update.HasKey(u => u.Id);
        update.Property(u => u.Id).ValueGeneratedNever();
        update.Property(u => u.LastCheckedAt).HasConversion(new DateTimeOffsetToBinaryConverter());
        update.Property(u => u.AvailablePublishedAt).HasConversion(new DateTimeOffsetToBinaryConverter());
        update.Ignore(u => u.Failure);
        update.Ignore(u => u.Offer);
        update.Ignore(u => u.Announced);
    }
}

/// <summary>A Repository registered with the service: where it lives and the protected secrets that open it.</summary>
internal sealed class RepositoryRegistration
{
    /// <summary>The repository ID from its marker.</summary>
    public Guid Id { get; set; }

    /// <summary>The name clients address it by (unique, case-insensitive).</summary>
    public required string Name { get; set; }

    public DestinationKind DestinationKind { get; set; }

    /// <summary>The destination folder: a local or external path, or a UNC path for an SMB share.</summary>
    public required string Path { get; set; }

    /// <summary>
    /// The GUID of the volume holding a local or external destination, captured at registration (or when a plan with a
    /// drive-connect trigger is saved): the drive-connect trigger recognizes the disk by it, and the destination is found
    /// through it if the disk comes back with another drive letter. <see langword="null"/> for a share.
    /// </summary>
    public Guid? VolumeId { get; set; }

    /// <summary>The destination's path below the root of <see cref="VolumeId"/> (empty for the root); set with it.</summary>
    public string? PathOnVolume { get; set; }

    /// <summary>
    /// The master key, DPAPI-protected (LocalMachine scope plus the install entropy, <see cref="KeyProtector"/>);
    /// <see langword="null"/> once the key was forgotten. Never stored unprotected.
    /// </summary>
    public byte[]? ProtectedMasterKey { get; set; }

    /// <summary>The share's user name and password, DPAPI-protected together; <see langword="null"/> for the computer account.</summary>
    public byte[]? ProtectedShareCredential { get; set; }

    /// <summary>The SID of the account that registered it: the owner for owner-of-resource checks.</summary>
    public required string OwnerSid { get; set; }

    public DateTimeOffset AddedAt { get; set; }
}

/// <summary>What kind of Destination a repository lives on. Stored as its number; never renumber.</summary>
internal enum DestinationKind
{
    Local = 1,
    External = 2,
    Smb = 3,
}

/// <summary>A record that belongs to one account (its owner SID).</summary>
internal interface IOwned
{
    string OwnerSid { get; }
}

/// <summary>One Run (ADR 0012): what it was, who it belongs to, and how it ended. Its warnings are <see cref="RunWarningRecord"/>s.</summary>
internal sealed class RunRecord : IOwned
{
    public Guid Id { get; set; }

    public RunKindValue Kind { get; set; }

    public RunStatusValue Status { get; set; }

    /// <summary>What started it: <c>manual</c> for a client's request.</summary>
    public required string Trigger { get; set; }

    /// <summary>More about what started it, for history (a run that waited for idle as long as its plan allows); <see langword="null"/> for nothing more.</summary>
    public string? TriggerDetails { get; set; }

    /// <summary>The stable code of <see cref="TriggerDetails"/> (Contracts.ServiceMessageCodes); <see langword="null"/> for none.</summary>
    public string? TriggerDetailsCode { get; set; }

    /// <summary>The values <see cref="TriggerDetails"/> names, for <see cref="TriggerDetailsCode"/>'s texts.</summary>
    public List<string>? TriggerDetailsArgs { get; set; }

    /// <summary>The SID of the account it belongs to: the caller who started it, or the plan owner.</summary>
    public required string OwnerSid { get; set; }

    public Guid RepositoryId { get; set; }

    /// <summary>The repository's registered name when the run started (kept if the registration goes away).</summary>
    public required string RepositoryName { get; set; }

    public List<string> Sources { get; set; } = [];

    /// <summary>The plan it ran for (kept if the plan is deleted); <see langword="null"/> for none.</summary>
    public Guid? PlanId { get; set; }

    public string? PlanName { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? EndedAt { get; set; }

    public string? SnapshotId { get; set; }

    /// <summary>Why it Failed or was Interrupted.</summary>
    public string? Error { get; set; }

    /// <summary>The stable code of <see cref="Error"/> (Contracts.ServiceMessageCodes); <see langword="null"/> for none.</summary>
    public string? ErrorCode { get; set; }

    /// <summary>The values <see cref="Error"/> names, for <see cref="ErrorCode"/>'s texts.</summary>
    public List<string>? ErrorArgs { get; set; }

    public int WarningCount { get; set; }

    // The summary; all null when the run ended before it began its work. Files, Dirs and DurationMs are shared by every kind.
    public long? Files { get; set; }

    public long? Dirs { get; set; }

    public long? BytesRead { get; set; }

    public long? BytesAdded { get; set; }

    public long? DurationMs { get; set; }

    /// <summary>A restore's target folder; <see langword="null"/> for other kinds.</summary>
    public string? TargetPath { get; set; }

    // A restore's numbers beyond Files, Dirs and DurationMs; all null when it ended before it began restoring.
    public long? BytesWritten { get; set; }

    public long? FilesSkipped { get; set; }

    public long? FilesFailed { get; set; }

    /// <summary>A restore's files written alongside an existing file (keep both); null for restores recorded before it was kept.</summary>
    public long? FilesKeptBoth { get; set; }

    // A verify's findings (Packs checked, PacksDataRead, ProblemsFound); null for other kinds and when it ended before checking.
    public int? Packs { get; set; }

    public int? PacksDataRead { get; set; }

    public int? ProblemsFound { get; set; }

    // What a prune reclaimed; null for other kinds, dry runs, and when it ended before it began.
    public int? PacksDeleted { get; set; }

    public int? PacksRepacked { get; set; }

    public long? BytesFreed { get; set; }

    // What a forget kept and removed; null for other kinds, dry runs, and when it ended before it began.
    public int? SnapshotsKept { get; set; }

    public int? SnapshotsRemoved { get; set; }

    /// <summary>Records why the run Failed, was Skipped or Interrupted: the English <paramref name="message"/>, its stable <paramref name="code"/> and the values it names.</summary>
    public void SetError(string message, string code, params string[] args)
    {
        Error = message;
        ErrorCode = code;
        ErrorArgs = [.. args];
    }
}

/// <summary>One warning of a run, in the order it was recorded.</summary>
internal sealed class RunWarningRecord
{
    public long Id { get; set; }

    public Guid RunId { get; set; }

    public int Sequence { get; set; }

    public string? Path { get; set; }

    public required string Message { get; set; }

    /// <summary>The stable code of <see cref="Message"/> (Contracts.ServiceMessageCodes); <see langword="null"/> for none.</summary>
    public string? Code { get; set; }

    /// <summary>The values <see cref="Message"/> names, for <see cref="Code"/>'s texts.</summary>
    public List<string>? Args { get; set; }
}

/// <summary>What a run does. Stored as its number; never renumber.</summary>
internal enum RunKindValue
{
    Backup = 1,
    Restore = 2,
    Verify = 3,
    Forget = 4,
    Prune = 5,
    ChangePassword = 6,
    NewRecoveryKey = 7,
}

/// <summary>Where a run is, or how it ended. Stored as its number; never renumber.</summary>
internal enum RunStatusValue
{
    Running = 1,
    Succeeded = 2,
    CompletedWithWarnings = 3,
    Failed = 4,
    Cancelled = 5,

    /// <summary>The service stopped (shut down or crashed) while the run was in progress.</summary>
    Interrupted = 6,

    /// <summary>A scheduled run a condition held back (on battery); the plan runs once the condition clears.</summary>
    Skipped = 7,
}

/// <summary>
/// A Plan (ADR 0012): what to back up, into which registered repository, when, and with what retention. Owned by one
/// account. Its triggers are <see cref="PlanTriggerRecord"/>s.
/// </summary>
internal sealed class PlanRecord : IOwned
{
    public Guid Id { get; set; }

    /// <summary>The SID of the account that created it: the owner of its runs and snapshots.</summary>
    public required string OwnerSid { get; set; }

    /// <summary>Unique among the owner's plans (case-insensitive); recorded in each snapshot with the ID.</summary>
    public required string Name { get; set; }

    /// <summary>The registered repository (no foreign key: removing a registration leaves the plan, which then fails to run).</summary>
    public Guid RepositoryId { get; set; }

    public List<string> Sources { get; set; } = [];

    public List<string> Excludes { get; set; } = [];

    public List<PlanTriggerRecord> Triggers { get; set; } = [];

    /// <summary>Condition: scheduled runs wait while on battery.</summary>
    public bool NotOnBattery { get; set; }

    /// <summary>Condition: scheduled runs into a cloud destination wait on a metered connection (no effect until M5).</summary>
    public bool NotOnMeteredConnection { get; set; }

    /// <summary>
    /// Condition (ADR 0020): scheduled and catch-up runs wait until every session of the owner where the tray app reports
    /// has been idle for <see cref="IdleMinutes"/>, for at most <see cref="IdleMaxWaitMinutes"/>.
    /// </summary>
    public bool WaitForIdle { get; set; }

    /// <summary>How long the owner must have been idle for a run waiting for idle to start.</summary>
    public int IdleMinutes { get; set; } = DefaultIdleMinutes;

    /// <summary>How long a run waits for idle at most, from when it came due, before it starts anyway.</summary>
    public int IdleMaxWaitMinutes { get; set; } = DefaultIdleMaxWaitMinutes;

    // The retention policy (Core RetentionPolicy): null is unlimited, 0 turns a rule off.
    public int? KeepLast { get; set; }

    public int? KeepHourly { get; set; }

    public int? KeepDaily { get; set; }

    public int? KeepWeekly { get; set; }

    public int? KeepMonthly { get; set; }

    public int? KeepYearly { get; set; }

    /// <summary>Back up cloud files that are not stored locally (downloading them).</summary>
    public bool IncludeCloudOnlyFiles { get; set; }

    /// <summary>Its triggers start no runs while paused; "run now" still does.</summary>
    public bool Paused { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The idle time a plan waits for unless it says otherwise (ADR 0020).</summary>
    public const int DefaultIdleMinutes = 10;

    /// <summary>The longest a run waits for idle unless its plan says otherwise: 4 hours (ADR 0020).</summary>
    public const int DefaultIdleMaxWaitMinutes = 240;

    /// <summary>The retention policy as the engine takes it.</summary>
    public RetentionPolicy Retention => new()
    {
        KeepLast = KeepLast,
        KeepHourly = KeepHourly,
        KeepDaily = KeepDaily,
        KeepWeekly = KeepWeekly,
        KeepMonthly = KeepMonthly,
        KeepYearly = KeepYearly,
    };
}

/// <summary>One Trigger of a plan, in the order the client gave them.</summary>
internal sealed class PlanTriggerRecord
{
    public long Id { get; set; }

    public Guid PlanId { get; set; }

    public int Sequence { get; set; }

    public TriggerKindValue Kind { get; set; }

    /// <summary><see cref="TriggerKindValue.Interval"/>: minutes between runs.</summary>
    public int? IntervalMinutes { get; set; }

    /// <summary><see cref="TriggerKindValue.Daily"/> and <see cref="TriggerKindValue.Weekly"/>: minutes after local midnight.</summary>
    public int? MinuteOfDay { get; set; }

    /// <summary><see cref="TriggerKindValue.Weekly"/>: the days, as <see cref="WeekdaysValue"/> flags.</summary>
    public WeekdaysValue? Days { get; set; }
}

/// <summary>What kind of Trigger it is. Stored as its number; never renumber.</summary>
internal enum TriggerKindValue
{
    Interval = 1,
    Daily = 2,
    Weekly = 3,
    DriveConnect = 4,
}

/// <summary>Days of the week as flags. Stored as their number; never renumber.</summary>
[Flags]
internal enum WeekdaysValue
{
    None = 0,
    Monday = 1,
    Tuesday = 2,
    Wednesday = 4,
    Thursday = 8,
    Friday = 16,
    Saturday = 32,
    Sunday = 64,
}

/// <summary>
/// A plan's Trigger state (ADR 0012, ADR 0015): when its schedule last came due, when it comes due next, how the last
/// due run went, and whether a run is waiting for its conditions. One per plan with time triggers; reset when the plan's
/// triggers are saved or it is resumed.
/// </summary>
internal sealed class PlanScheduleRecord
{
    public Guid PlanId { get; set; }

    /// <summary>When the schedule last came due, or when its triggers were saved: the time triggers count from.</summary>
    public DateTimeOffset LastDueAt { get; set; }

    /// <summary>When it comes due next as last computed; <see langword="null"/> when no trigger is time-based.</summary>
    public DateTimeOffset? NextDueAt { get; set; }

    /// <summary>What happened when it last came due (started, coalesced, skipped, ...); <see langword="null"/> before that.</summary>
    public string? LastOutcome { get; set; }

    /// <summary>Since when a run held back by a condition waits for it to clear; <see langword="null"/> when none waits.</summary>
    public DateTimeOffset? WaitingSince { get; set; }
}

/// <summary>
/// A repository's maintenance schedule (ADR 0012, ADR 0015): how often the service prunes it and verifies it, and when
/// each last came due. The scheduler starts a Maintenance run when an interval has passed since the last one. One per
/// registered repository, created with the defaults when the scheduler or a client first looks at it.
/// </summary>
internal sealed class MaintenanceScheduleRecord
{
    /// <summary>The default interval of prune: weekly.</summary>
    public const int DefaultPruneEveryDays = 7;

    /// <summary>The default interval of structural verify: weekly.</summary>
    public const int DefaultVerifyEveryDays = 7;

    /// <summary>The default interval of data verify: monthly (every 30 days).</summary>
    public const int DefaultDataVerifyEveryDays = 30;

    /// <summary>The default share of packs a data verify reads: 5%.</summary>
    public const int DefaultDataVerifyPercent = 5;

    public Guid RepositoryId { get; set; }

    /// <summary>Days between prunes; <see langword="null"/> for never.</summary>
    public int? PruneEveryDays { get; set; } = DefaultPruneEveryDays;

    /// <summary>Days between structural verifies; <see langword="null"/> for never.</summary>
    public int? VerifyEveryDays { get; set; } = DefaultVerifyEveryDays;

    /// <summary>Days between data verifies (a structural verify that also reads a sample of packs); <see langword="null"/> for never.</summary>
    public int? DataVerifyEveryDays { get; set; } = DefaultDataVerifyEveryDays;

    /// <summary>The share of packs a data verify reads, in percent (1 to 100).</summary>
    public int DataVerifyPercent { get; set; } = DefaultDataVerifyPercent;

    /// <summary>Condition: maintenance waits while the PC runs on battery.</summary>
    public bool NotOnBattery { get; set; } = true;

    /// <summary>When a prune last came due (or the repository was registered): the prune interval counts from here.</summary>
    public DateTimeOffset LastPruneAt { get; set; }

    /// <summary>When a verify of either kind last came due: the structural verify interval counts from here.</summary>
    public DateTimeOffset LastVerifyAt { get; set; }

    /// <summary>When a data verify last came due: the data verify interval counts from here.</summary>
    public DateTimeOffset LastDataVerifyAt { get; set; }

    /// <summary>Since when due maintenance waits for its conditions to clear; <see langword="null"/> when none waits.</summary>
    public DateTimeOffset? WaitingSince { get; set; }
}

/// <summary>
/// One of the service's PC-wide settings, changed by administrators (ADR 0008): a value by key. A key without a row has
/// its default.
/// </summary>
/// <remarks>The yes/no settings are <see cref="SettingFlag"/>s.</remarks>
internal sealed class SettingRecord
{
    public required string Key { get; set; }

    public required string Value { get; set; }
}

/// <summary>
/// The outcome of the Update check (ADR 0017): when it last ran, its error, and the newer release on offer. One row
/// (<see cref="SingleId"/>), created by the first check.
/// </summary>
internal sealed class UpdateCheckRecord
{
    public const int SingleId = 1;

    public int Id { get; set; } = SingleId;

    /// <summary>When the last check ended; <see langword="null"/> before the first (and after checking was turned off).</summary>
    public DateTimeOffset? LastCheckedAt { get; set; }

    /// <summary>Why the last check failed, in English; <see langword="null"/> when it succeeded.</summary>
    public string? LastError { get; set; }

    /// <summary>The stable code of <see cref="LastError"/> (Contracts.ServiceMessageCodes).</summary>
    public string? LastErrorCode { get; set; }

    /// <summary>The values <see cref="LastError"/> names, for <see cref="LastErrorCode"/>'s texts.</summary>
    public List<string>? LastErrorArgs { get; set; }

    /// <summary>The release on offer (SemVer); <see langword="null"/> for none. It stays until the running version reaches it.</summary>
    public string? AvailableVersion { get; set; }

    public DateTimeOffset? AvailablePublishedAt { get; set; }

    /// <summary>Its page, with its release notes.</summary>
    public string? ReleaseNotesUrl { get; set; }

    /// <summary>Its MSI for the service's architecture.</summary>
    public string? AssetName { get; set; }

    public long? AssetSize { get; set; }

    /// <summary>Where the MSI is downloaded from.</summary>
    public string? AssetUrl { get; set; }

    /// <summary>The MSI's SHA-256 from the release's <c>SHA256SUMS</c>, in lowercase hex: what a download must match.</summary>
    public string? AssetSha256 { get; set; }

    /// <summary>The newest version clients were told is available (the feed's update_available event), so each is told once.</summary>
    public string? AnnouncedVersion { get; set; }

    /// <summary>
    /// Why the last check failed (<see cref="LastError"/>, <see cref="LastErrorCode"/> and <see cref="LastErrorArgs"/>
    /// together); <see langword="null"/> when it succeeded.
    /// </summary>
    public UpdateCheckFailure? Failure
    {
        get => LastError is { } error ? new UpdateCheckFailure(error, LastErrorCode ?? string.Empty, LastErrorArgs ?? []) : null;
        set => (LastError, LastErrorCode, LastErrorArgs) = (value?.Error, value?.Code, value is null ? null : [.. value.Args]);
    }

    /// <summary>
    /// The release on offer (the Available and Asset columns together); <see langword="null"/> for none. It stays until
    /// the running version reaches it.
    /// </summary>
    public ReleaseOffer? Offer
    {
        get => SemanticVersion.TryParse(AvailableVersion, out var version)
            && AssetName is { } name && AssetSize is { } size && AssetSha256 is { } sha256
            && Uri.TryCreate(AssetUrl, UriKind.Absolute, out var url)
            ? new ReleaseOffer(version, AvailablePublishedAt, Uri.TryCreate(ReleaseNotesUrl, UriKind.Absolute, out var notes) ? notes : null, name, size, url, sha256)
            : null;
        set
        {
            AvailableVersion = value?.Version.ToString();
            AvailablePublishedAt = value?.PublishedAt;
            ReleaseNotesUrl = value?.ReleaseNotesUrl?.ToString();
            AssetName = value?.AssetName;
            AssetSize = value?.AssetSize;
            AssetUrl = value?.AssetUrl.ToString();
            AssetSha256 = value?.AssetSha256;
        }
    }

    /// <summary><see cref="AnnouncedVersion"/> as a version; <see langword="null"/> before the first is told.</summary>
    public SemanticVersion? Announced
    {
        get => SemanticVersion.TryParse(AnnouncedVersion, out var version) ? version : null;
        set => AnnouncedVersion = value?.ToString();
    }
}

/// <summary>Why an update check failed: in English, its stable code (Contracts.ServiceMessageCodes) and the values it names.</summary>
internal sealed record UpdateCheckFailure(string Error, string Code, IReadOnlyList<string> Args);

/// <summary>A release on offer: its version, when it was published, its page, and its MSI for the service's architecture.</summary>
/// <param name="Version">Its version.</param>
/// <param name="PublishedAt">When it was published.</param>
/// <param name="ReleaseNotesUrl">Its page, with its release notes.</param>
/// <param name="AssetName">Its MSI's name.</param>
/// <param name="AssetSize">The MSI's size in bytes.</param>
/// <param name="AssetUrl">Where the MSI is downloaded from.</param>
/// <param name="AssetSha256">The MSI's SHA-256 from the release's <c>SHA256SUMS</c>, in lowercase hex: what a download must match.</param>
internal sealed record ReleaseOffer(
    SemanticVersion Version, DateTimeOffset? PublishedAt, Uri? ReleaseNotesUrl, string AssetName, long AssetSize, Uri AssetUrl, string AssetSha256);
