using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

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

/// <summary>One Run (ADR 0012): what it was, who it belongs to, and how it ended. Its warnings are <see cref="RunWarningRecord"/>s.</summary>
internal sealed class RunRecord
{
    public Guid Id { get; set; }

    public RunKindValue Kind { get; set; }

    public RunStatusValue Status { get; set; }

    /// <summary>What started it: <c>manual</c> for a client's request.</summary>
    public required string Trigger { get; set; }

    /// <summary>The SID of the account it belongs to: the caller who started it, or the plan owner.</summary>
    public required string OwnerSid { get; set; }

    public Guid RepositoryId { get; set; }

    /// <summary>The repository's registered name when the run started (kept if the registration goes away).</summary>
    public required string RepositoryName { get; set; }

    public List<string> Sources { get; set; } = [];

    public string? PlanName { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? EndedAt { get; set; }

    public string? SnapshotId { get; set; }

    /// <summary>Why it Failed or was Interrupted.</summary>
    public string? Error { get; set; }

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
}

/// <summary>One warning of a run, in the order it was recorded.</summary>
internal sealed class RunWarningRecord
{
    public long Id { get; set; }

    public Guid RunId { get; set; }

    public int Sequence { get; set; }

    public string? Path { get; set; }

    public required string Message { get; set; }
}

/// <summary>What a run does. Stored as its number; never renumber.</summary>
internal enum RunKindValue
{
    Backup = 1,
    Restore = 2,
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
}
