using System.ComponentModel;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using ShadowBackup.Storage;

using static ShadowBackup.Windows.SmbNativeMethods;

namespace ShadowBackup.Windows;

/// <summary>
/// An <see cref="IStorageBackend"/> for a repository on an SMB share (<c>\\nas\backups\pc</c>), ADR 0016. It keeps the
/// local backend's write protocol (temporary file, flush, rename into place), so the format's crash guarantees hold, and
/// adds three things:
/// <list type="bullet">
/// <item>an optional credential that <see cref="Connect"/> uses to connect the share for this logon session
/// (<c>WNetAddConnection2</c>); <see cref="Dispose"/> disconnects it. Without one the current account is used.</item>
/// <item>bounded retries with backoff for network errors (<see cref="RetryingStorageBackend"/>), safe because every
/// operation is idempotent under put-if-absent.</item>
/// <item>a share that cannot be reached, or a connection lost for good, surfaces as
/// <see cref="StorageUnreachableException"/>; refused credentials as <see cref="StorageCredentialsRejectedException"/>.</item>
/// </list>
/// Dispose it at the end of the run.
/// </summary>
public sealed class SmbStorageBackend : IStorageBackend, IDisposable
{
    private readonly RetryingStorageBackend _inner;
    private bool _connected;

    private SmbStorageBackend(string rootPath, string shareName, RetryPolicy? retryPolicy, TimeProvider? timeProvider)
    {
        RootPath = rootPath;
        ShareName = shareName;
        _inner = new RetryingStorageBackend(new UncFolderBackend(rootPath, shareName), IsNetworkError, retryPolicy, timeProvider);
    }

    /// <summary>The repository folder, as a UNC path.</summary>
    public string RootPath { get; }

    /// <summary>The share the repository lives on: <c>\\server\share</c>.</summary>
    public string ShareName { get; }

    /// <summary>
    /// Whether <paramref name="path"/> is a UNC path (<c>\\server\share\...</c>) that this backend serves.
    /// Device paths (<c>\\?\</c>, <c>\\.\</c>) are not.
    /// </summary>
    public static bool IsUncPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Length > 2
            && IsSeparator(path[0]) && IsSeparator(path[1])
            && path[2] is not ('?' or '.')
            && !IsSeparator(path[2]);
    }

    /// <summary>
    /// Connects to the share holding <paramref name="uncPath"/> and checks that it can be reached.
    /// The repository folder itself need not exist yet (<c>init</c> creates it).
    /// </summary>
    /// <param name="uncPath">The repository folder: <c>\\server\share\folder...</c>.</param>
    /// <param name="credential">The account to connect the share with; the current account when null.</param>
    /// <param name="retryPolicy">Retries for network errors; <see cref="RetryPolicy.Default"/> when null.</param>
    /// <param name="timeProvider">The clock the retry backoff waits on.</param>
    /// <exception cref="ArgumentException"><paramref name="uncPath"/> is not a UNC path naming a share.</exception>
    /// <exception cref="StorageUnreachableException">The server or the share cannot be reached.</exception>
    /// <exception cref="StorageCredentialsRejectedException">The share refused the credentials or the current account.</exception>
    public static SmbStorageBackend Connect(string uncPath, NetworkCredential? credential = null, RetryPolicy? retryPolicy = null, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(uncPath);
        var shareName = ShareOf(uncPath)
            ?? throw new ArgumentException($"'{uncPath}' is not a UNC path of the form \\\\server\\share\\folder.", nameof(uncPath));
        var backend = new SmbStorageBackend(Path.GetFullPath(uncPath).TrimEnd('\\'), shareName, retryPolicy, timeProvider);
        try
        {
            if (credential is not null)
            {
                backend.AddConnection(credential);
            }

            backend.Probe(credential);
            return backend;
        }
        catch
        {
            backend.Dispose();
            throw;
        }
    }

    public Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
        MapAsync(() => _inner.PutIfAbsentAsync(name, content, cancellationToken));

    public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default) =>
        MapAsync(() => _inner.GetAsync(name, cancellationToken));

    public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default) =>
        MapAsync(() => _inner.GetRangeAsync(name, offset, length, cancellationToken));

    public Task DeleteAsync(string name, CancellationToken cancellationToken = default) =>
        MapAsync(async () =>
        {
            await _inner.DeleteAsync(name, cancellationToken).ConfigureAwait(false);
            return true;
        });

    public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var enumerator = _inner.ListAsync(prefix, cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        yield break;
                    }
                }
                catch (Exception ex) when (IsNetworkError(ex))
                {
                    throw ConnectionLost(ex);
                }

                yield return enumerator.Current;
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Disconnects the share if <see cref="Connect"/> connected it with a credential.</summary>
    public void Dispose()
    {
        if (_connected)
        {
            _connected = false;
            _ = WNetCancelConnection2(ShareName, 0, force: false);
        }
    }

    /// <summary>Whether an error is a network failure (worth retrying, and a lost connection if retries do not help).</summary>
    internal static bool IsNetworkError(Exception exception) =>
        exception is IOException && Win32Error(exception) is
            ErrorRemoteNotListening or ErrorBadNetPath or ErrorUnexpectedNetworkError or ErrorNetworkNameDeleted
            or ErrorBadNetName or ErrorSemaphoreTimeout or ErrorVirtualCircuitDisconnected or ErrorNoNetOrBadPath
            or ErrorNoNetwork or ErrorNetworkUnreachable or ErrorHostUnreachable or ErrorConnectionAborted;

    private static bool IsCredentialError(int error) => error is
        ErrorAccessDenied or ErrorInvalidPassword or ErrorSessionCredentialConflict or ErrorLogonFailure
        or ErrorAccountRestriction or ErrorInvalidLogonHours or ErrorInvalidWorkstation or ErrorPasswordExpired
        or ErrorAccountDisabled or ErrorLogonTypeNotGranted or ErrorPasswordMustChange or ErrorAccountLockedOut;

    private static int? Win32Error(Exception exception) =>
        (exception.HResult & 0xFFFF0000) == 0x80070000 ? exception.HResult & 0xFFFF : null;

    private static bool IsSeparator(char c) => c is '\\' or '/';

    private static string? ShareOf(string path)
    {
        if (!IsUncPath(path))
        {
            return null;
        }

        var parts = path[2..].Split(['\\', '/'], 3);
        return parts.Length >= 2 && parts[0].Length > 0 && parts[1].Length > 0 ? $@"\\{parts[0]}\{parts[1]}" : null;
    }

    private static string AccountOf(NetworkCredential? credential) =>
        credential is null ? $"the current account ({Environment.UserDomainName}\\{Environment.UserName})"
        : string.IsNullOrEmpty(credential.Domain) ? $"'{credential.UserName}'"
        : $"'{credential.Domain}\\{credential.UserName}'";

    private void AddConnection(NetworkCredential credential)
    {
        var remoteName = Marshal.StringToHGlobalUni(ShareName);
        try
        {
            var resource = new NetResource { Type = ResourceTypeDisk, RemoteName = remoteName };
            var userName = string.IsNullOrEmpty(credential.Domain) ? credential.UserName : $@"{credential.Domain}\{credential.UserName}";
            var error = WNetAddConnection2(ref resource, credential.Password, userName, 0);
            if (error != 0)
            {
                throw ConnectFailed(error, credential, new Win32Exception(error));
            }

            _connected = true;
        }
        finally
        {
            Marshal.FreeHGlobal(remoteName);
        }
    }

    /// <summary>Touches the share root, so an unreachable share or a refused account fails now, with a clear error.</summary>
    private void Probe(NetworkCredential? credential)
    {
        try
        {
            if (!Directory.Exists(ShareName + @"\"))
            {
                _ = File.GetAttributes(ShareName + @"\");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && Win32Error(ex) is { } error)
        {
            throw ConnectFailed(error, credential, ex);
        }
    }

    private StorageException ConnectFailed(int error, NetworkCredential? credential, Exception cause)
    {
        if (IsCredentialError(error))
        {
            var detail = error == ErrorSessionCredentialConflict
                ? "Windows already holds a connection to this server with other credentials; disconnect it first"
                : cause.Message.TrimEnd('.', ' ', '\r', '\n');
            var fix = credential is null
                ? "Give this account access to the share, or set credentials for this destination."
                : "Check the user name and password for this destination.";
            return new StorageCredentialsRejectedException($"The share {ShareName} refused {AccountOf(credential)}: {detail}. {fix}", cause);
        }

        if (error is ErrorRemoteNotListening or ErrorBadNetPath or ErrorBadNetName or ErrorNoNetOrBadPath or ErrorNoNetwork
            or ErrorNetworkUnreachable or ErrorHostUnreachable or ErrorUnexpectedNetworkError or ErrorSemaphoreTimeout
            or ErrorNetworkNameDeleted or ErrorVirtualCircuitDisconnected or ErrorConnectionAborted or ErrorNotConnected)
        {
            return new StorageUnreachableException(
                $"The share {ShareName} cannot be reached: {cause.Message.TrimEnd('.', ' ', '\r', '\n')}. "
                + "Check that the device is on and connected to the network, and that the path is right.",
                cause);
        }

        return new StorageException($"The share {ShareName} cannot be used: {cause.Message}", cause);
    }

    private StorageUnreachableException ConnectionLost(Exception cause) =>
        new($"Lost the connection to the share {ShareName} and could not get it back: {cause.Message.TrimEnd('.', ' ', '\r', '\n')}.", cause);

    private async Task<T> MapAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNetworkError(ex))
        {
            throw ConnectionLost(ex);
        }
    }

    /// <summary>
    /// The local backend over the UNC folder, except that listing a folder that does not exist first touches the share,
    /// so a share that went away is an error and not an empty listing.
    /// </summary>
    private sealed class UncFolderBackend(string rootPath, string shareName) : IStorageBackend
    {
        private readonly LocalFileSystemBackend _files = new(rootPath);

        public Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
            _files.PutIfAbsentAsync(name, content, cancellationToken);

        public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default) => _files.GetAsync(name, cancellationToken);

        public Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default) =>
            _files.GetRangeAsync(name, offset, length, cancellationToken);

        public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (!Directory.Exists(rootPath))
            {
                _ = File.GetAttributes(shareName + @"\");
            }

            await foreach (var name in _files.ListAsync(prefix, cancellationToken).ConfigureAwait(false))
            {
                yield return name;
            }
        }

        public Task DeleteAsync(string name, CancellationToken cancellationToken = default) => _files.DeleteAsync(name, cancellationToken);
    }
}
