using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ShadowBackup.Windows;

/// <summary>
/// System events from Windows power notifications, with callbacks rather than a window, so they work in a session-0
/// service: sleep and wake-up (<c>PowerRegisterSuspendResumeNotification</c>) and the AC or battery power source
/// (<c>PowerSettingRegisterNotification</c> for <c>GUID_ACDC_POWER_SOURCE</c>). Dispose to unregister.
/// </summary>
public sealed partial class WindowsSystemEvents : ISystemEvents, IDisposable
{
    private const uint DeviceNotifyCallback = 2;
    private const uint PbtApmSuspend = 0x4;
    private const uint PbtApmResumeAutomatic = 0x12;
    private const uint PbtPowerSettingChange = 0x8013;
    private const int PowerSettingDataOffset = 20;
    private const byte AcLineOffline = 0;

    private static readonly Guid AcDcPowerSource = new("5D3E9A59-E9D5-4B00-A6BD-FF34FF516548");

    private readonly GCHandle _self;
    private readonly IntPtr _subscription;
    private readonly IntPtr _suspendResume;
    private readonly IntPtr _powerSource;
    private volatile bool _onBattery;
    private bool _disposed;

    /// <summary>Reads the current power source and registers for the notifications.</summary>
    /// <exception cref="System.ComponentModel.Win32Exception">Windows refused a registration.</exception>
    public unsafe WindowsSystemEvents()
    {
        _onBattery = GetSystemPowerStatus(out var status) && status.AcLineStatus == AcLineOffline;
        _self = GCHandle.Alloc(this);
        _subscription = Marshal.AllocHGlobal(2 * IntPtr.Size);
        Marshal.WriteIntPtr(_subscription, (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint>)&OnNotification);
        Marshal.WriteIntPtr(_subscription, IntPtr.Size, GCHandle.ToIntPtr(_self));
        try
        {
            Check(PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, _subscription, out _suspendResume));
            var setting = AcDcPowerSource;
            Check(PowerSettingRegisterNotification(in setting, DeviceNotifyCallback, _subscription, out _powerSource));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public event EventHandler<SystemEventArgs>? Raised;

    public bool OnBattery => _onBattery;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_powerSource != IntPtr.Zero)
        {
            _ = PowerSettingUnregisterNotification(_powerSource);
        }

        if (_suspendResume != IntPtr.Zero)
        {
            _ = PowerUnregisterSuspendResumeNotification(_suspendResume);
        }

        // No callback runs once both are unregistered.
        Marshal.FreeHGlobal(_subscription);
        _self.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint OnNotification(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            if (GCHandle.FromIntPtr(context).Target is WindowsSystemEvents events)
            {
                events.Handle(type, setting);
            }
        }
#pragma warning disable CA1031 // An exception must not cross into the power manager's thread.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        return 0;
    }

    private void Handle(uint type, IntPtr setting)
    {
        switch (type)
        {
            case PbtApmSuspend:
                Raised?.Invoke(this, new SystemEventArgs(SystemEventKind.Suspending));
                break;
            case PbtApmResumeAutomatic:
                Raised?.Invoke(this, new SystemEventArgs(SystemEventKind.Resumed));
                break;
            case PbtPowerSettingChange when setting != IntPtr.Zero:
                // POWERBROADCAST_SETTING: the setting GUID, the data length, then a DWORD: 0 AC, 1 battery, 2 UPS.
                var onBattery = Marshal.ReadInt32(setting, PowerSettingDataOffset) != 0;
                if (onBattery != _onBattery)
                {
                    _onBattery = onBattery;
                    Raised?.Invoke(this, new SystemEventArgs(SystemEventKind.PowerSourceChanged));
                }

                break;
        }
    }

    private static void Check(uint error)
    {
        if (error != 0)
        {
            throw new System.ComponentModel.Win32Exception((int)error);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerRegisterSuspendResumeNotification(uint flags, IntPtr recipient, out IntPtr registration);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerUnregisterSuspendResumeNotification(IntPtr registration);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerSettingRegisterNotification(in Guid setting, uint flags, IntPtr recipient, out IntPtr registration);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerSettingUnregisterNotification(IntPtr registration);
}
