using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>The app's settings store, in memory.</summary>
internal sealed class MemorySettingsStore : IAppSettingsStore
{
    private AppSettings _settings = new();

    public AppSettings Load() => Volatile.Read(ref _settings);

    public void Save(AppSettings settings) => Volatile.Write(ref _settings, settings);

    /// <summary>Changes the saved settings, as Settings or another run of the app would.</summary>
    public void Update(Func<AppSettings, AppSettings> change) => Save(change(Load()));
}

/// <summary>The tray icon shell edge: records every state the tray showed, and lets a test pick a menu item.</summary>
internal sealed class RecordingTray : ITrayShell
{
    private readonly List<TrayState> _states = [];

    /// <summary>Every state shown so far, oldest first.</summary>
    public IReadOnlyList<TrayState> States
    {
        get
        {
            lock (_states)
            {
                return [.. _states];
            }
        }
    }

    /// <summary>What the tray shows now; <see langword="null"/> before anything.</summary>
    public TrayState? Current
    {
        get
        {
            lock (_states)
            {
                return _states.Count > 0 ? _states[^1] : null;
            }
        }
    }

    public void Show(TrayState state)
    {
        lock (_states)
        {
            _states.Add(state);
        }
    }

    /// <summary>The menu item with <paramref name="text"/> in the menu shown now.</summary>
    public TrayMenuItem Item(string text) =>
        Current?.Menu.SingleOrDefault(item => item.Text == text)
        ?? throw new InvalidOperationException($"The tray menu has no item '{text}': {string.Join(", ", Current?.Menu.Select(i => i.Text) ?? [])}");
}

/// <summary>The "start at sign-in" registration, in memory.</summary>
internal sealed class MemoryStartup : IStartAtSignIn
{
    public bool IsEnabled { get; set; }
}
