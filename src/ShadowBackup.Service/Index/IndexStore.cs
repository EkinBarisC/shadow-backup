using System.Globalization;
using System.Text.Json;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ShadowBackup.Service.Index;

/// <summary>
/// The Index cache file (ADR 0012): trees keyed by Blob ID with their entries, and the snapshots whose trees are all
/// cached. Opening it checks its schema and integrity; a cache that fails either is deleted and created again, since
/// everything in it can be rebuilt from the repositories. Writers use <see cref="BeginWrite"/>; readers <see cref="Read"/>.
/// A reader whose query fails while the service runs says so (<see cref="ReportFailure"/>): the indexer then checks the
/// cache the same way and rebuilds it if it is damaged, so the slow path does not last until the next start.
/// </summary>
internal sealed partial class IndexStore
{
    private static readonly string[] Tables = ["Entries", "Snapshots", "Trees"];
    private readonly string _connectionString;

    private IndexStore(string path)
    {
        Path = path;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
    }

    /// <summary>The cache file.</summary>
    public string Path { get; }

    /// <summary>A reader of the cache failed (<see cref="ReportFailure"/>).</summary>
    public event EventHandler? Failed;

    /// <summary>Tells that reading the cache failed, so it is checked and rebuilt if damaged.</summary>
    public void ReportFailure() => Failed?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Checks the cache as <see cref="Open"/> does and, if it is damaged, deletes and creates it again; returns whether it
    /// did. A cache still held open by a reader is left for the next failure to try again.
    /// </summary>
    public bool RebuildIfDamaged(ILogger logger)
    {
        // While the service runs the cache has its tables: one without any (a delete that got only part way) is damaged.
        if (Damage(migrated: true) is not { } damage)
        {
            return false;
        }

        LogRebuilding(logger, Path, damage);
        try
        {
            Delete();
        }
        catch (IOException ex)
        {
            LogRebuildDeferred(logger, Path, ex.Message);
            return false;
        }

        Migrate();
        return true;
    }

    /// <summary>
    /// Opens the cache at <paramref name="path"/>, creating it if needed. A file that is not a database, fails SQLite's
    /// integrity check, lacks a table or was made by a newer version is deleted first, so the cache is rebuilt.
    /// </summary>
    public static IndexStore Open(string path, ILogger logger)
    {
        var store = new IndexStore(path);
        if (File.Exists(path) && store.Damage(migrated: false) is { } damage)
        {
            LogRebuilding(logger, path, damage);
            store.Delete();
        }

        try
        {
            store.Migrate();
        }
        catch (SqliteException ex)
        {
            LogRebuilding(logger, path, ex.Message);
            store.Delete();
            store.Migrate();
        }

        return store;
    }

    /// <summary>A writer in one transaction; dispose it without <see cref="IndexWriter.Commit"/> to leave the cache unchanged.</summary>
    public IndexWriter BeginWrite()
    {
        // A writer that cannot prepare its statements (a damaged cache) must not leave the file open: it could not be
        // deleted to rebuild it until the connection is finalized.
        var connection = Connect();
        try
        {
            return new IndexWriter(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>A reader for one query or call.</summary>
    public IndexReader Read() => new(Connect());

    private SqliteConnection Connect()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout = 10000; PRAGMA foreign_keys = OFF;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Why the existing file cannot be used, or <see langword="null"/> if it can; with <paramref name="migrated"/>, a file
    /// with no tables yet cannot either.
    /// </summary>
    private string? Damage(bool migrated)
    {
        try
        {
            using var connection = Connect();
            using (var check = connection.CreateCommand())
            {
                check.CommandText = "PRAGMA quick_check;";
                if (check.ExecuteScalar() as string is not "ok" and var result)
                {
                    return $"its integrity check failed ({result})";
                }
            }

            var tables = new List<string>();
            using (var list = connection.CreateCommand())
            {
                list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
                using var reader = list.ExecuteReader();
                while (reader.Read())
                {
                    tables.Add(reader.GetString(0));
                }
            }

            using var context = CreateContext();
            var applied = context.Database.GetAppliedMigrations().ToList();
            if (applied.Except(context.Database.GetMigrations()).FirstOrDefault() is { } unknown)
            {
                return $"a newer version made it (migration {unknown})";
            }

            if (applied.Count == 0)
            {
                return migrated ? "it has no tables" : null;
            }

            return Tables.Except(tables).FirstOrDefault() is { } missing ? $"its table {missing} is missing" : null;
        }
        catch (SqliteException ex)
        {
            return ex.Message;
        }
    }

    private void Migrate()
    {
        using (var context = CreateContext())
        {
            context.Database.Migrate();
        }

        using var connection = Connect();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL;";
        command.ExecuteNonQuery();
    }

    private IndexDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<IndexDbContext>().UseSqlite(_connectionString).Options);

    private void Delete()
    {
        // The database last: if a reader still holds a journal file, the cache is left whole for the next try.
        foreach (var suffix in new[] { "-wal", "-shm", "-journal", "" })
        {
            File.Delete(Path + suffix);
        }
    }

    /// <summary>The stored number of an entry type; never renumber.</summary>
    internal static int TypeNumber(TreeEntryType type) => type switch
    {
        TreeEntryType.File => 1,
        TreeEntryType.Dir => 2,
        TreeEntryType.Symlink => 3,
        TreeEntryType.Junction => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    internal static TreeEntryType TypeOf(int number) => number switch
    {
        2 => TreeEntryType.Dir,
        3 => TreeEntryType.Symlink,
        4 => TreeEntryType.Junction,
        _ => TreeEntryType.File,
    };

    /// <summary>How a repository ID is stored (EF's text form of a GUID).</summary>
    internal static string Key(Guid repositoryId) => repositoryId.ToString("D").ToUpperInvariant();

    internal static string PathsJson(IReadOnlyList<string> paths) => JsonSerializer.Serialize(paths);

    internal static string Ticks(long ticks) => ticks.ToString(CultureInfo.InvariantCulture);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deleting the index cache {Path} to rebuild it: {Reason}")]
    private static partial void LogRebuilding(ILogger logger, string path, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The index cache {Path} could not be deleted yet; it is tried again when it fails next: {Reason}")]
    private static partial void LogRebuildDeferred(ILogger logger, string path, string reason);
}

/// <summary>One entry of a cached tree, as read back.</summary>
/// <param name="Name">The entry's name.</param>
/// <param name="Type">File, folder or link.</param>
/// <param name="Size">A file's size.</param>
/// <param name="Mtime">The last-write time, if stored.</param>
/// <param name="LinkTarget">A link's target.</param>
/// <param name="Fingerprint">A file's content fingerprint (hex), <see cref="TreeItem.ContentFingerprint"/>.</param>
/// <param name="Subtree">A folder's tree Blob ID (hex).</param>
internal sealed record CachedItem(
    string Name, TreeEntryType Type, long? Size, DateTimeOffset? Mtime, string? LinkTarget, string? Fingerprint, string? Subtree);

/// <summary>A snapshot as the cache records it.</summary>
internal sealed record CachedSnapshotInfo(string Id, string RootTree, DateTimeOffset Time, Guid? PlanId, string? OwnerSid);

/// <summary>Reads the cache over one connection.</summary>
internal sealed partial class IndexReader(SqliteConnection connection) : IDisposable
{
    private const string EntryColumns =
        "e.Name, e.Type, e.Size, e.Mtime, e.LinkTarget, e.Fingerprint, s.BlobId FROM Entries e LEFT JOIN Trees s ON s.Id = e.SubtreeId";

    /// <summary>The connection, for the queries in the other parts of this class.</summary>
    private SqliteConnection Connection => connection;

    /// <summary>The snapshots of <paramref name="repositoryId"/> whose trees are all cached.</summary>
    public List<CachedSnapshotInfo> Snapshots(Guid repositoryId)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT n.SnapshotId, t.BlobId, n.Time, n.PlanId, n.OwnerSid FROM Snapshots n JOIN Trees t ON t.Id = n.RootTreeId WHERE n.RepositoryId = $repository";
        command.Parameters.AddWithValue("$repository", IndexStore.Key(repositoryId));
        using var reader = command.ExecuteReader();
        var snapshots = new List<CachedSnapshotInfo>();
        while (reader.Read())
        {
            snapshots.Add(new CachedSnapshotInfo(
                reader.GetString(0),
                Convert.ToHexStringLower((byte[])reader[1]),
                new DateTimeOffset(reader.GetInt64(2), TimeSpan.Zero),
                reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3)),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return snapshots;
    }

    /// <summary>Whether snapshot <paramref name="snapshotId"/> of <paramref name="repositoryId"/> is cached.</summary>
    public bool HasSnapshot(Guid repositoryId, string snapshotId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM Snapshots WHERE RepositoryId = $repository AND SnapshotId = $snapshot";
        command.Parameters.AddWithValue("$repository", IndexStore.Key(repositoryId));
        command.Parameters.AddWithValue("$snapshot", snapshotId);
        return command.ExecuteScalar() is not null;
    }

    /// <summary>The cache's row ID of tree <paramref name="treeId"/>, or <see langword="null"/> if it is not cached.</summary>
    public long? FindTree(string treeId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id FROM Trees WHERE BlobId = $blob";
        command.Parameters.AddWithValue("$blob", Convert.FromHexString(treeId));
        return command.ExecuteScalar() is long id ? id : null;
    }

    /// <summary>Up to <paramref name="limit"/> entries of cached tree <paramref name="tree"/> from position <paramref name="from"/>.</summary>
    public List<CachedItem> Entries(long tree, int from, int limit)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {EntryColumns} WHERE e.TreeId = $tree AND e.Position >= $from ORDER BY e.Position LIMIT $limit";
        command.Parameters.AddWithValue("$tree", tree);
        command.Parameters.AddWithValue("$from", from);
        command.Parameters.AddWithValue("$limit", limit);
        return ReadItems(command);
    }

    /// <summary>The entry named exactly <paramref name="name"/> in cached tree <paramref name="tree"/>, if any.</summary>
    public CachedItem? Find(long tree, string name)
    {
        using var command = connection.CreateCommand();
        // Without statistics SQLite would range-scan the folder by the primary key instead.
        command.CommandText =
            "SELECT e.Name, e.Type, e.Size, e.Mtime, e.LinkTarget, e.Fingerprint, s.BlobId FROM Entries e INDEXED BY IX_Entries_TreeId_Name " +
            "LEFT JOIN Trees s ON s.Id = e.SubtreeId WHERE e.TreeId = $tree AND e.Name = $name LIMIT 1";
        command.Parameters.AddWithValue("$tree", tree);
        command.Parameters.AddWithValue("$name", name);
        return ReadItems(command).FirstOrDefault();
    }

    /// <summary>The accounts that own cached snapshots of <paramref name="repositoryId"/> (unowned ones left out).</summary>
    public List<string> SnapshotOwners(Guid repositoryId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT OwnerSid FROM Snapshots WHERE RepositoryId = $repository AND OwnerSid IS NOT NULL";
        command.Parameters.AddWithValue("$repository", IndexStore.Key(repositoryId));
        using var reader = command.ExecuteReader();
        var owners = new List<string>();
        while (reader.Read())
        {
            owners.Add(reader.GetString(0));
        }

        return owners;
    }

    /// <summary>
    /// The size of the files in the cached snapshots of <paramref name="repositoryId"/> that <paramref name="ownerFilter"/>
    /// owns (every snapshot for <see langword="null"/>), each distinct content (fingerprint) counted once.
    /// </summary>
    public long LogicalSize(Guid repositoryId, string? ownerFilter)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            WITH RECURSIVE reached(Id) AS (
                SELECT RootTreeId FROM Snapshots
                WHERE RepositoryId = $repository AND ($owner IS NULL OR OwnerSid = $owner COLLATE NOCASE)
                UNION
                SELECT e.SubtreeId FROM Entries e JOIN reached r ON e.TreeId = r.Id WHERE e.SubtreeId IS NOT NULL)
            SELECT COALESCE(SUM(Size), 0) FROM (
                SELECT MAX(e.Size) AS Size FROM Entries e JOIN reached r ON e.TreeId = r.Id
                WHERE e.Type = 1 AND e.Fingerprint IS NOT NULL
                GROUP BY e.Fingerprint)
            """;
        command.Parameters.AddWithValue("$repository", IndexStore.Key(repositoryId));
        command.Parameters.AddWithValue("$owner", (object?)ownerFilter ?? DBNull.Value);
        return command.ExecuteScalar() is long size ? size : 0;
    }

    public void Dispose() => connection.Dispose();

    private static List<CachedItem> ReadItems(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var items = new List<CachedItem>();
        while (reader.Read())
        {
            items.Add(new CachedItem(
                reader.GetString(0),
                IndexStore.TypeOf(reader.GetInt32(1)),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.IsDBNull(3) ? null : new DateTimeOffset(reader.GetInt64(3), TimeSpan.Zero),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : Convert.ToHexStringLower((byte[])reader[5]),
                reader.IsDBNull(6) ? null : Convert.ToHexStringLower((byte[])reader[6])));
        }

        return items;
    }
}

/// <summary>
/// Writes the cache in one transaction. A tree is added only after all its subtrees are, so a cached tree always has
/// its whole subtree cached: finding a tree ID cached ends the walk below it.
/// </summary>
internal sealed class IndexWriter : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _transaction;
    private readonly SqliteCommand _findTree;
    private readonly SqliteCommand _addTree;
    private readonly SqliteCommand _addEntry;
    private readonly SqliteCommand _addName;
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);

    internal IndexWriter(SqliteConnection connection)
    {
        _connection = connection;
        _transaction = connection.BeginTransaction();

        _findTree = Command("SELECT Id FROM Trees WHERE BlobId = $blob");
        _findTree.Parameters.Add("$blob", SqliteType.Blob);
        _addTree = Command("INSERT INTO Trees (BlobId) VALUES ($blob) RETURNING Id");
        _addTree.Parameters.Add("$blob", SqliteType.Blob);
        _addEntry = Command(
            "INSERT INTO Entries (TreeId, Position, Name, Type, Size, Mtime, Fingerprint, SubtreeId, LinkTarget) " +
            "VALUES ($tree, $position, $name, $type, $size, $mtime, $fingerprint, $subtree, $link)");
        foreach (var name in new[] { "$tree", "$position", "$name", "$type", "$size", "$mtime", "$fingerprint", "$subtree", "$link" })
        {
            _addEntry.Parameters.Add(new SqliteParameter { ParameterName = name });
        }

        // Every distinct name once, for search (NameSearch indexes it through a trigger).
        _addName = Command("INSERT INTO Names (Name, Folded) VALUES ($name, $folded) ON CONFLICT (Name) DO NOTHING");
        _addName.Parameters.Add("$name", SqliteType.Text);
        _addName.Parameters.Add("$folded", SqliteType.Text);

        _findTree.Prepare();
        _addTree.Prepare();
        _addEntry.Prepare();
        _addName.Prepare();
    }

    /// <summary>The cache's row ID of tree <paramref name="treeId"/>, or <see langword="null"/> if it is not cached.</summary>
    public long? FindTree(string treeId)
    {
        _findTree.Parameters[0].Value = Convert.FromHexString(treeId);
        return _findTree.ExecuteScalar() is long id ? id : null;
    }

    /// <summary>Adds tree <paramref name="treeId"/>; every folder in <paramref name="items"/> must have its subtree's row ID.</summary>
    public long AddTree(string treeId, IReadOnlyList<(TreeItem Item, long? Subtree)> items)
    {
        _addTree.Parameters[0].Value = Convert.FromHexString(treeId);
        var id = (long)_addTree.ExecuteScalar()!;
        var p = _addEntry.Parameters;
        for (var i = 0; i < items.Count; i++)
        {
            var (item, subtree) = items[i];
            p[0].Value = id;
            p[1].Value = i;
            p[2].Value = item.Name;
            p[3].Value = IndexStore.TypeNumber(item.Type);
            p[4].Value = (object?)item.Size ?? DBNull.Value;
            p[5].Value = item.Mtime is { } mtime ? mtime.UtcTicks : DBNull.Value;
            p[6].Value = item.ContentFingerprint is { } fingerprint ? Convert.FromHexString(fingerprint) : DBNull.Value;
            p[7].Value = (object?)subtree ?? DBNull.Value;
            p[8].Value = (object?)item.LinkTarget ?? DBNull.Value;
            _addEntry.ExecuteNonQuery();
            if (_names.Add(item.Name))
            {
                _addName.Parameters[0].Value = item.Name;
                _addName.Parameters[1].Value = NamePattern.Fold(item.Name);
                _addName.ExecuteNonQuery();
            }
        }

        return id;
    }

    /// <summary>
    /// Caches tree <paramref name="treeId"/> and every tree below it that is not cached yet, reading each with
    /// <paramref name="read"/>; returns its row ID. A cached tree ends the walk: its whole subtree is cached already.
    /// </summary>
    public async Task<long> IndexTreeAsync(
        string treeId, Func<string, CancellationToken, Task<IReadOnlyList<TreeItem>>> read, CancellationToken cancellationToken)
    {
        if (FindTree(treeId) is { } cached)
        {
            return cached;
        }

        var items = await read(treeId, cancellationToken).ConfigureAwait(false);
        var rows = new (TreeItem, long?)[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            rows[i] = (item, item.Subtree is { } subtree ? await IndexTreeAsync(subtree, read, cancellationToken).ConfigureAwait(false) : null);
        }

        return AddTree(treeId, rows);
    }

    /// <summary>The IDs of the cached snapshots of <paramref name="repositoryId"/>.</summary>
    public HashSet<string> SnapshotIds(Guid repositoryId)
    {
        using var command = Command("SELECT SnapshotId FROM Snapshots WHERE RepositoryId = $repository");
        command.Parameters.AddWithValue("$repository", IndexStore.Key(repositoryId));
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    /// <summary>Records that <paramref name="snapshot"/>'s trees are all cached, from root <paramref name="rootTree"/>.</summary>
    public void AddSnapshot(Guid repositoryId, SnapshotInfo snapshot, long rootTree)
    {
        using var command = Command(
            "INSERT OR REPLACE INTO Snapshots (RepositoryId, SnapshotId, RootTreeId, Time, PlanId, PlanName, OwnerSid, Host, Paths) " +
            "VALUES ($repository, $snapshot, $root, $time, $plan, $planName, $owner, $host, $paths)");
        command.Parameters.AddWithValue("$repository", IndexStore.Key(repositoryId));
        command.Parameters.AddWithValue("$snapshot", snapshot.Id);
        command.Parameters.AddWithValue("$root", rootTree);
        command.Parameters.AddWithValue("$time", snapshot.Time.UtcTicks);
        command.Parameters.AddWithValue("$plan", snapshot.Plan is { } plan ? IndexStore.Key(plan.Id) : DBNull.Value);
        command.Parameters.AddWithValue("$planName", (object?)snapshot.Plan?.Name ?? DBNull.Value);
        command.Parameters.AddWithValue("$owner", (object?)snapshot.OwnerSid ?? DBNull.Value);
        command.Parameters.AddWithValue("$host", snapshot.Host);
        command.Parameters.AddWithValue("$paths", IndexStore.PathsJson(snapshot.Paths));
        command.ExecuteNonQuery();
    }

    /// <summary>Drops cached snapshot <paramref name="snapshotId"/> (its trees stay until <see cref="DeleteUnreferencedTrees"/>).</summary>
    public void RemoveSnapshot(Guid repositoryId, string snapshotId)
    {
        using var command = Command("DELETE FROM Snapshots WHERE RepositoryId = $repository AND SnapshotId = $snapshot");
        command.Parameters.AddWithValue("$repository", IndexStore.Key(repositoryId));
        command.Parameters.AddWithValue("$snapshot", snapshotId);
        command.ExecuteNonQuery();
    }

    /// <summary>Drops every cached snapshot of <paramref name="repositoryId"/>; returns how many.</summary>
    public int RemoveRepository(Guid repositoryId)
    {
        using var command = Command("DELETE FROM Snapshots WHERE RepositoryId = $repository");
        command.Parameters.AddWithValue("$repository", IndexStore.Key(repositoryId));
        return command.ExecuteNonQuery();
    }

    /// <summary>Deletes the trees no cached snapshot reaches any more; returns how many.</summary>
    public int DeleteUnreferencedTrees()
    {
        using var command = Command(
            """
            CREATE TEMP TABLE IF NOT EXISTS Reached (Id INTEGER PRIMARY KEY);
            DELETE FROM temp.Reached;
            WITH RECURSIVE Reach(Id) AS (
                SELECT RootTreeId FROM Snapshots
                UNION
                SELECT e.SubtreeId FROM Entries e JOIN Reach r ON e.TreeId = r.Id WHERE e.SubtreeId IS NOT NULL
            )
            INSERT INTO temp.Reached SELECT Id FROM Reach;
            DELETE FROM Entries WHERE TreeId NOT IN (SELECT Id FROM temp.Reached);
            DELETE FROM Trees WHERE Id NOT IN (SELECT Id FROM temp.Reached);
            """);
        command.ExecuteNonQuery();
        using var changes = Command("SELECT changes()");
        var deleted = (int)(long)changes.ExecuteScalar()!;
        if (deleted > 0)
        {
            using var names = Command("DELETE FROM Names WHERE NOT EXISTS (SELECT 1 FROM Entries e INDEXED BY IX_Entries_Name WHERE e.Name = Names.Name)");
            names.ExecuteNonQuery();
            _names.Clear();
        }

        return deleted;
    }

    public void Commit() => _transaction.Commit();

    public void Dispose()
    {
        _findTree.Dispose();
        _addTree.Dispose();
        _addEntry.Dispose();
        _addName.Dispose();
        _transaction.Dispose();
        _connection.Dispose();
    }

    private SqliteCommand Command(string sql)
    {
        var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = sql;
        return command;
    }
}
