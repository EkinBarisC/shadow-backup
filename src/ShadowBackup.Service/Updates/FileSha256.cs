using System.Security.Cryptography;

namespace ShadowBackup.Service.Updates;

/// <summary>A file's SHA-256, in lowercase hex, as a release's <c>SHA256SUMS</c> lists it.</summary>
internal static class FileSha256
{
    public static async Task<string> OfAsync(string path, CancellationToken cancellationToken)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        await using (file.ConfigureAwait(false))
        {
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
        }
    }
}
