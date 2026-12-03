using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>The session's keyboard and mouse input, as a test sets it: how long the user has been away.</summary>
internal sealed class FakeSessionInput : ISessionInput
{
    private long _idleTicks;

    public uint SessionId { get; init; } = 1;

    public TimeSpan IdleTime
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref _idleTicks));
        set => Interlocked.Exchange(ref _idleTicks, value.Ticks);
    }
}
