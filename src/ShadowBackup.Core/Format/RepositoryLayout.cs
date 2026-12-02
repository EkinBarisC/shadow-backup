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

    public static string KeyName(string id) => KeysPrefix + id;

    /// <summary>Content-addressed ID: lowercase hex SHA-256 of the stored bytes.</summary>
    public static string ContentId(ReadOnlySpan<byte> stored) => Convert.ToHexStringLower(SHA256.HashData(stored));
}
