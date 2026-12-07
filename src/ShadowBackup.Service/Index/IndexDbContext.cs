using Microsoft.EntityFrameworkCore;

namespace ShadowBackup.Service.Index;

/// <summary>
/// The schema of the Index cache (ADR 0012): <c>index.db</c> beside the state database, evolved through the migrations in
/// <c>Index/Migrations</c>. Everything in it is derived from repositories and can be deleted and rebuilt at any time, which
/// is why it is a file of its own. Trees are keyed by their Blob ID, so a folder shared by many snapshots is stored once.
/// Reads and bulk writes go through <see cref="IndexStore"/> with plain SQL; this model only describes the schema.
/// </summary>
internal sealed class IndexDbContext(DbContextOptions<IndexDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var tree = modelBuilder.Entity<CachedTree>();
        tree.ToTable("Trees");
        tree.HasKey(t => t.Id);
        tree.Property(t => t.BlobId).IsRequired();
        tree.HasIndex(t => t.BlobId).IsUnique();

        var entry = modelBuilder.Entity<CachedEntry>();
        entry.ToTable("Entries");
        entry.HasKey(e => new { e.TreeId, e.Position });
        entry.Property(e => e.Name).IsRequired();
        entry.HasIndex(e => new { e.TreeId, e.Name });

        var snapshot = modelBuilder.Entity<CachedSnapshot>();
        snapshot.ToTable("Snapshots");
        snapshot.HasKey(s => new { s.RepositoryId, s.SnapshotId });
        snapshot.Property(s => s.SnapshotId).IsRequired();
        snapshot.Property(s => s.Host).IsRequired();
        snapshot.Property(s => s.Paths).IsRequired();
        snapshot.HasIndex(s => s.RootTreeId);
    }
}

/// <summary>A cached tree: one folder's listing, stored once per Blob ID.</summary>
internal sealed class CachedTree
{
    public long Id { get; set; }

    /// <summary>The tree's Blob ID (32 bytes).</summary>
    public required byte[] BlobId { get; set; }
}

/// <summary>One entry of a cached tree, at its position in the stored order (names sorted ordinally).</summary>
internal sealed class CachedEntry
{
    public long TreeId { get; set; }

    public int Position { get; set; }

    public required string Name { get; set; }

    /// <summary>The entry type (<see cref="IndexStore"/> maps <see cref="TreeEntryType"/> to stable numbers).</summary>
    public int Type { get; set; }

    public long? Size { get; set; }

    /// <summary>Last-write time as UTC ticks.</summary>
    public long? Mtime { get; set; }

    /// <summary>A file's content fingerprint (16 bytes, a hash of its chunk list).</summary>
    public byte[]? Fingerprint { get; set; }

    /// <summary>A folder's cached tree (<see cref="CachedTree.Id"/>).</summary>
    public long? SubtreeId { get; set; }

    public string? LinkTarget { get; set; }
}

/// <summary>A snapshot whose trees are all cached: what queries join on to stay within what a caller may see.</summary>
internal sealed class CachedSnapshot
{
    public Guid RepositoryId { get; set; }

    /// <summary>The full snapshot ID (64 hex characters).</summary>
    public required string SnapshotId { get; set; }

    /// <summary>Its root tree (<see cref="CachedTree.Id"/>).</summary>
    public long RootTreeId { get; set; }

    /// <summary>When the backup started, as UTC ticks.</summary>
    public long Time { get; set; }

    public Guid? PlanId { get; set; }

    public string? PlanName { get; set; }

    /// <summary>The owner's SID; <see langword="null"/> for an unowned snapshot (administrators only).</summary>
    public string? OwnerSid { get; set; }

    public required string Host { get; set; }

    /// <summary>The source paths, as a JSON array.</summary>
    public required string Paths { get; set; }
}
