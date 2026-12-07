using System.Diagnostics;
using System.Runtime.InteropServices;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>The keyboard and mouse input of the app's own session, from <c>GetLastInputInfo</c> (ADR 0020).</summary>
internal sealed partial class SessionInput : ISessionInput
{
    public uint SessionId { get; } = (uint)Process.GetCurrentProcess().SessionId;

    public TimeSpan IdleTime
    {
        get
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfo(ref info))
            {
                return TimeSpan.Zero;
            }

            // Both are milliseconds since boot, wrapping every 49.7 days: the unsigned difference is right across a wrap.
            return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LastInputInfo info);
}
