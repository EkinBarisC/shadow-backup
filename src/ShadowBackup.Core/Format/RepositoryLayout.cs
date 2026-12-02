using System.Security.Cryptography;

namespace ShadowBackup.Format;

/// <summary>Object names and constants of the on-disk layout (docs/format.md §2).</summary>
internal static class RepositoryLayout
{
    /// <summary>The only format version this build reads and writes.</summary>
    public const int FormatVersion = 1;

    public const string MarkerName = "shadow-backup.repo";
    public const string ConfigName = "config";
    public const string KeysPrefix = "keys/";

    public const string SnapshotsPrefix = "snapshots/";
    public const string IndexPrefix = "index/";
    public const string DataPrefix = "data/";
    public const string LocksPrefix = "locks/";

    public static string KeyName(string id) => KeysPrefix + id;

    public static string SnapshotName(string id) => SnapshotsPrefix + id;

    public static string IndexName(string id) => IndexPrefix + id;

    public static string LockName(string id) => LocksPrefix + id;

    /// <summary><c>data/&lt;first two hex chars&gt;/&lt;id&gt;</c>.</summary>
    public static string PackName(string id) => $"{DataPrefix}{id[..2]}/{id}";

    /// <summary>Content-addressed ID: lowercase hex SHA-256 of the stored bytes.</summary>
    public static string ContentId(ReadOnlySpan<byte> stored) => Convert.ToHexStringLower(SHA256.HashData(stored));
}
