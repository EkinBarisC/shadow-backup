namespace ShadowBackup.Windows;

/// <summary>
/// The one source of the system events the scheduler reacts to (ADR 0015): the PC going to sleep and waking up, and
/// switching between AC power and battery. Production uses <see cref="WindowsSystemEvents"/>; tests use a fake.
/// </summary>
public interface ISystemEvents
{
    /// <summary>Whether the PC runs on battery right now (an unknown power source counts as AC).</summary>
    bool OnBattery { get; }

    /// <summary>
    /// Raised on a thread of the source's choosing, after the state the event describes is visible through this
    /// object. Handlers must return quickly.
    /// </summary>
    event EventHandler<SystemEventArgs>? Raised;
}

/// <summary>What happened.</summary>
public enum SystemEventKind
{
    /// <summary>The PC is going to sleep or hibernate.</summary>
    Suspending = 1,

    /// <summary>The PC woke up from sleep or hibernation.</summary>
    Resumed = 2,

    /// <summary>The PC switched between AC power and battery (see <see cref="ISystemEvents.OnBattery"/>).</summary>
    PowerSourceChanged = 3,
}

/// <summary>One system event.</summary>
public sealed class SystemEventArgs(SystemEventKind kind) : EventArgs
{
    public SystemEventKind Kind { get; } = kind;
}
