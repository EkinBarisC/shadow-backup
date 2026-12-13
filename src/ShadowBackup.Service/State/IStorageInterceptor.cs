using ShadowBackup.Storage;

namespace ShadowBackup.Service.State;

/// <summary>
/// Wraps the storage of every repository the service opens with its stored key. The service registers none; a test
/// registers one to hold a run part-way through its reads.
/// </summary>
internal interface IStorageInterceptor
{
    IStorageBackend Wrap(IStorageBackend backend);
}
