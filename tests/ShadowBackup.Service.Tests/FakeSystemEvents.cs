using ShadowBackup.Windows;

namespace ShadowBackup.Service.Tests;

/// <summary>System events a test raises by hand: sleep, wake-up, AC or battery power, and volumes plugged in.</summary>
internal sealed class FakeSystemEvents : ISystemEvents
{
    private volatile bool _onBattery;

    public event EventHandler<SystemEventArgs>? Raised;

    public bool OnBattery => _onBattery;

    public void Suspend() => Raise(SystemEventKind.Suspending);

    public void Resume() => Raise(SystemEventKind.Resumed);

    /// <summary>Switches to battery (<see langword="true"/>) or AC power and raises the change.</summary>
    public void SwitchToBattery(bool onBattery)
    {
        _onBattery = onBattery;
        Raise(SystemEventKind.PowerSourceChanged);
    }

    /// <summary>The volume with GUID <paramref name="volumeId"/> arrives (a disk is plugged in).</summary>
    public void ConnectVolume(Guid volumeId) => Raised?.Invoke(this, new SystemEventArgs(SystemEventKind.VolumeArrived, volumeId));

    private void Raise(SystemEventKind kind) => Raised?.Invoke(this, new SystemEventArgs(kind));
}
