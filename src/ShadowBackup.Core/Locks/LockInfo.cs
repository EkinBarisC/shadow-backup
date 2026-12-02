namespace ShadowBackup;

/// <summary>A Lock found in the repository (docs/format.md §12).</summary>
/// <param name="Id">The lock's ID (its file name under <c>locks/</c>).</param>
/// <param name="Exclusive">Exclusive (prune) or shared (backup, restore, forget).</param>
/// <param name="Host">Machine name of the holder.</param>
/// <param name="Pid">Process ID of the holder.</param>
/// <param name="Operation">What the holder is doing, e.g. <c>backup</c>.</param>
/// <param name="Created">When the lock was first taken.</param>
/// <param name="Refreshed">When the holder last refreshed it.</param>
/// <param name="IsStale">Not refreshed for 30 minutes: the holder has probably crashed.</param>
/// <param name="IsHolderGone">The holder ran on this machine and its process no longer exists.</param>
public sealed record LockInfo(
    string Id,
    bool Exclusive,
    string Host,
    int Pid,
    string Operation,
    DateTimeOffset Created,
    DateTimeOffset Refreshed,
    bool IsStale,
    bool IsHolderGone)
{
    /// <summary>Stale and provably dead: removed automatically by anyone who needs the repository.</summary>
    public bool IsRemovableAutomatically => IsStale && IsHolderGone;
}
