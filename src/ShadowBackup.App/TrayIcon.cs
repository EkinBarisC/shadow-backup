using System.Runtime.InteropServices;

using Microsoft.Win32;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>
/// The notification-area icon (<c>Shell_NotifyIcon</c>) and its menu, on a hidden window of the UI thread (the XAML
/// message loop pumps it). The icon is drawn per status (<see cref="TrayIconArt"/>): the logo, with a badge for every
/// status but "protected", in the colours of the taskbar's light or dark theme (followed when it changes). A left click (or Enter) raises <see cref="Activated"/>; a right click (or the menu key) opens the menu of
/// the last <see cref="TrayState"/>. Windows App SDK has no tray API, hence the Win32 calls.
/// </summary>
internal sealed unsafe partial class TrayIcon : ITrayShell, IDisposable
{
    private const string WindowClass = "ShadowBackup.TrayIcon";
    private const uint IconId = 1;
    private const uint CallbackMessage = 0x8000 + 1; // WM_APP + 1
    private const uint NotifyIconVersion4 = 4;

    private static TrayIcon? s_current;

    private readonly IntPtr _window;
    private readonly uint _taskbarCreated;
    private TrayState? _state;
    private bool _lightTaskbar = TaskbarIsLight();
    private IntPtr _icon;
    private bool _added;

    public TrayIcon()
    {
        if (s_current is not null)
        {
            throw new InvalidOperationException("The app has one tray icon.");
        }

        s_current = this;
        var instance = GetModuleHandleW(null);
        fixed (char* className = WindowClass)
        {
            var windowClass = new WndClassEx
            {
                Size = (uint)sizeof(WndClassEx),
                WindowProcedure = (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&WindowProcedure,
                Instance = instance,
                ClassName = className,
            };
            _ = RegisterClassExW(&windowClass);
            _window = CreateWindowExW(0, className, className, 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        }

        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    }

    /// <summary>The user clicked the icon (or pressed Enter on it): open the window.</summary>
    public event EventHandler? Activated;

    public void Show(TrayState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var previous = _state;
        _state = state;
        if (previous is null || previous.Badge != state.Badge)
        {
            Redraw(state);
        }
        else
        {
            Apply(state);
        }
    }

    /// <summary>Draws the icon for <paramref name="state"/> again and shows it.</summary>
    private void Redraw(TrayState state)
    {
        var old = _icon;
        _icon = DrawIcon(state.Badge, _lightTaskbar);
        Apply(state);
        if (old != IntPtr.Zero)
        {
            _ = DestroyIcon(old);
        }
    }

    /// <summary>Whether the taskbar uses the light theme (Settings &gt; Personalization &gt; Colors, "Windows mode").</summary>
    private static bool TaskbarIsLight() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is 1;

    public void Dispose()
    {
        if (s_current != this)
        {
            return;
        }

        if (_added)
        {
            var data = Data();
            _ = Shell_NotifyIconW(NotifyIconMessage.Delete, &data);
            _added = false;
        }

        _ = DestroyWindow(_window);
        if (_icon != IntPtr.Zero)
        {
            _ = DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }

        s_current = null;
    }

    private NotifyIconData Data() => new()
    {
        Size = (uint)sizeof(NotifyIconData),
        Window = _window,
        Id = IconId,
    };

    /// <summary>Adds the icon, or changes it to show <paramref name="state"/>.</summary>
    private void Apply(TrayState state)
    {
        var data = Data();
        data.Flags = 0x1 | 0x2 | 0x4 | 0x80; // NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP
        data.CallbackMessage = CallbackMessage;
        data.Icon = _icon;
        var tip = state.ToolTip.Length > 127 ? state.ToolTip[..127] : state.ToolTip;
        tip.AsSpan().CopyTo(new Span<char>(data.Tip, 128));
        if (_added)
        {
            _ = Shell_NotifyIconW(NotifyIconMessage.Modify, &data);
            return;
        }

        _added = Shell_NotifyIconW(NotifyIconMessage.Add, &data);
        if (_added)
        {
            data.TimeoutOrVersion = NotifyIconVersion4;
            _ = Shell_NotifyIconW(NotifyIconMessage.SetVersion, &data);
        }
    }

    [UnmanagedCallersOnly]
    private static IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (s_current is { } tray && window == tray._window)
        {
            try
            {
                if (tray.OnMessage(message, wParam, lParam))
                {
                    return IntPtr.Zero;
                }
            }
#pragma warning disable CA1031 // An exception must not cross into Windows; the tray keeps working.
            catch (Exception)
#pragma warning restore CA1031
            {
                return IntPtr.Zero;
            }
        }

        return DefWindowProcW(window, message, wParam, lParam);
    }

    private bool OnMessage(uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == _taskbarCreated)
        {
            // Explorer restarted: the icon is gone, add it again.
            _added = false;
            if (_state is { } state)
            {
                Apply(state);
            }

            return true;
        }

        if (message == 0x001A) // WM_SETTINGCHANGE: the taskbar may have switched between light and dark.
        {
            var light = TaskbarIsLight();
            if (light != _lightTaskbar)
            {
                _lightTaskbar = light;
                if (_state is { } shown)
                {
                    Redraw(shown);
                }
            }

            return false;
        }

        if (message != CallbackMessage)
        {
            return false;
        }

        // NOTIFYICON_VERSION_4: the event in the low word of lParam, the anchor point in wParam.
        switch ((uint)(lParam.ToInt64() & 0xFFFF))
        {
            case 0x0400: // NIN_SELECT: a click
            case 0x0401: // NIN_KEYSELECT: Enter or space
                Activated?.Invoke(this, EventArgs.Empty);
                break;
            case 0x007B: // WM_CONTEXTMENU: a right click or the menu key
                ShowMenu((short)(wParam.ToInt64() & 0xFFFF), (short)((wParam.ToInt64() >> 16) & 0xFFFF));
                break;
            default:
                break;
        }

        return true;
    }

    private void ShowMenu(int x, int y)
    {
        if (_state is not { } state)
        {
            return;
        }

        var menu = CreatePopupMenu();
        try
        {
            for (var i = 0; i < state.Menu.Count; i++)
            {
                var item = state.Menu[i];
                if (item.IsSeparator)
                {
                    _ = AppendMenuW(menu, 0x800, 0, null); // MF_SEPARATOR
                }
                else
                {
                    _ = AppendMenuW(menu, item.Invoke is null ? 0x1u : 0x0u, (nuint)(i + 1), item.Text); // MF_GRAYED or MF_STRING
                }
            }

            // The menu closes when the user clicks elsewhere only if this window is in the foreground.
            _ = SetForegroundWindow(_window);
            var chosen = TrackPopupMenuEx(menu, 0x0100 | 0x0002, x, y, _window, IntPtr.Zero); // TPM_RETURNCMD | TPM_RIGHTBUTTON
            _ = PostMessageW(_window, 0, IntPtr.Zero, IntPtr.Zero);
            if (chosen > 0 && chosen <= state.Menu.Count && state.Menu[chosen - 1].Invoke is { } invoke)
            {
                _ = invoke();
            }
        }
        finally
        {
            _ = DestroyMenu(menu);
        }
    }

    /// <summary>A small icon (the system's size for it) marked with <paramref name="badge"/> on a light or dark taskbar.</summary>
    private static IntPtr DrawIcon(TrayBadge badge, bool lightTaskbar)
    {
        var size = Math.Max(16, GetSystemMetrics(49)); // SM_CXSMICON
        var header = new BitmapInfoHeader
        {
            Size = (uint)sizeof(BitmapInfoHeader),
            Width = size,
            Height = -size, // top-down
            Planes = 1,
            BitCount = 32,
        };
        var screen = GetDC(IntPtr.Zero);
        var colorBitmap = CreateDIBSection(screen, &header, 0, out var bits, IntPtr.Zero, 0);
        _ = ReleaseDC(IntPtr.Zero, screen);
        TrayIconArt.Render(badge, lightTaskbar, size).CopyTo(new Span<uint>((void*)bits, size * size));

        // An all-zero mask: the colour bitmap's alpha decides what shows.
        var maskBits = new byte[((size + 15) / 16) * 2 * size];
        IntPtr mask;
        fixed (byte* zero = maskBits)
        {
            mask = CreateBitmap(size, size, 1, 1, (IntPtr)zero);
        }

        var info = new IconInfo { IsIcon = 1, Mask = mask, Color = colorBitmap };
        var icon = CreateIconIndirect(&info);
        _ = DeleteObject(mask);
        _ = DeleteObject(colorBitmap);
        return icon;
    }

    private enum NotifyIconMessage : uint
    {
        Add = 0,
        Modify = 1,
        Delete = 2,
        SetVersion = 4,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassEx
    {
        public uint Size;
        public uint Style;
        public IntPtr WindowProcedure;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public char* MenuName;
        public char* ClassName;
        public IntPtr SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        public fixed char Tip[128];
        public uint State;
        public uint StateMask;
        public fixed char Info[256];
        public uint TimeoutOrVersion;
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int IsIcon;
        public uint HotspotX;
        public uint HotspotY;
        public IntPtr Mask;
        public IntPtr Color;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr GetModuleHandleW(string? moduleName);

    [LibraryImport("user32.dll")]
    private static partial ushort RegisterClassExW(WndClassEx* windowClass);

    [LibraryImport("user32.dll")]
    private static partial IntPtr CreateWindowExW(uint exStyle, char* className, char* windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(IntPtr window);

    [LibraryImport("user32.dll")]
    private static partial IntPtr DefWindowProcW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string name);

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIconW(NotifyIconMessage message, NotifyIconData* data);

    [LibraryImport("user32.dll")]
    private static partial IntPtr CreatePopupMenu();

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenuW(IntPtr menu, uint flags, nuint id, string? text);

    [LibraryImport("user32.dll")]
    private static partial int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr parameters);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(IntPtr menu);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetDC(IntPtr window);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(IntPtr window, IntPtr dc);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateDIBSection(IntPtr dc, BitmapInfoHeader* info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateBitmap(int width, int height, uint planes, uint bitCount, IntPtr bits);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(IntPtr gdiObject);

    [LibraryImport("user32.dll")]
    private static partial IntPtr CreateIconIndirect(IconInfo* info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr icon);
}
