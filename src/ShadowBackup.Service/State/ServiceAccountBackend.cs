using System.Runtime.CompilerServices;
using System.Security.Principal;

using Microsoft.Win32.SafeHandles;

using ShadowBackup.Storage;

namespace ShadowBackup.Service.State;

/// <summary>
/// Reaches a registered repository as the service account, also while the calling code impersonates a client (a
/// restore writes its files as the caller, ADR 0008). The repository's destination is the service's: an SMB share is
/// connected with the stored credential for the service's logon session, and a local folder may be readable by the
/// service only, so the caller's token must never be the one that opens it.
/// </summary>
internal sealed class ServiceAccountBackend(IStorageBackend inner) : IStorageBackend
{
    public Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
        AsService(() => inner.PutIfAbsentAsync(name, content, cancellationToken));

    public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default) =>
        AsService(() => inner.GetAsync(name, cancellationToken));

    public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default) =>
        AsService(() => inner.GetRangeAsync(name, offset, length, cancellationToken));

    public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var names = await AsService(async () =>
        {
            var all = new List<string>();
            await foreach (var name in inner.ListAsync(prefix, cancellationToken).ConfigureAwait(false))
            {
                all.Add(name);
            }

            return all;
        }).ConfigureAwait(false);

        foreach (var name in names)
        {
            yield return name;
        }
    }

    public Task DeleteAsync(string name, CancellationToken cancellationToken = default) =>
        AsService(async () =>
        {
            await inner.DeleteAsync(name, cancellationToken).ConfigureAwait(false);
            return true;
        });

    /// <summary>Runs <paramref name="operation"/> as the process account: an invalid token reverts any impersonation for its duration.</summary>
    private static Task<T> AsService<T>(Func<Task<T>> operation) =>
        WindowsIdentity.RunImpersonatedAsync(SafeAccessTokenHandle.InvalidHandle, operation);
}
