using Microsoft.EntityFrameworkCore;

namespace ShadowBackup.Service.State;

/// <summary>
/// The service's local state (ADR 0012): SQLite at <see cref="ServiceSettings.DatabasePath"/>, evolved only through the
/// migrations in <c>State/Migrations</c>. The repository stays the source of truth for snapshots; nothing about
/// repository contents is kept here.
/// </summary>
internal sealed class StateDbContext(DbContextOptions<StateDbContext> options) : DbContext(options)
{
    public DbSet<RepositoryRegistration> Repositories => Set<RepositoryRegistration>();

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
