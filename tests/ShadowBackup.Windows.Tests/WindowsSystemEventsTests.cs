using ShadowBackup.Windows;

namespace ShadowBackup.Windows.Tests;

/// <summary>The production system-event source registers for power notifications without a window, and unregisters.</summary>
public sealed class WindowsSystemEventsTests
{
    [Fact]
    public void It_registers_for_power_notifications_reads_the_power_source_and_unregisters()
    {
        var events = new WindowsSystemEvents();
        var raised = new List<SystemEventKind>();
        events.Raised += (_, e) => raised.Add(e.Kind);

        // A desktop on AC or a laptop on battery: either way the state is readable, and a registration raises nothing.
        _ = events.OnBattery;
        events.Dispose();
        events.Dispose();

        Assert.DoesNotContain(SystemEventKind.Suspending, raised);
        Assert.DoesNotContain(SystemEventKind.Resumed, raised);
    }
}
