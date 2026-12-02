namespace ShadowBackup.Tests;

/// <summary>Calls back synchronously on the reporting thread, unlike <see cref="Progress{T}"/>, so tests see every report in order.</summary>
internal sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
