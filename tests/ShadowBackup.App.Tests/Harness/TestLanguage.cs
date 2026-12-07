using System.Globalization;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>
/// The language switch shell edge, with the app's real resources: <see cref="Text"/> reads the language the app shows
/// now, and <see cref="Switch"/> changes it at once (and the calling thread's UI culture, as the app does), records the
/// switch and raises <see cref="Switched"/>. "Follow Windows" is <see cref="WindowsLanguage"/>.
/// </summary>
internal sealed class TestLanguage(string windowsLanguage = AppLanguage.English) : ILanguageSwitch, IStrings
{
    private readonly List<string?> _switches = [];
    private ReswStrings _strings = new(windowsLanguage);

    public event EventHandler? Switched;

    /// <summary>The language "follow Windows" shows.</summary>
    public string WindowsLanguage { get; } = windowsLanguage;

    /// <summary>Every switch asked for so far, oldest first (<see langword="null"/>: follow Windows).</summary>
    public IReadOnlyList<string?> Switches
    {
        get
        {
            lock (_switches)
            {
                return [.. _switches];
            }
        }
    }

    public string Text(string key) => Volatile.Read(ref _strings).Text(key);

    public void Switch(string? language)
    {
        lock (_switches)
        {
            _switches.Add(language);
        }

        var shown = AppLanguage.Supported(language) ?? WindowsLanguage;
        Volatile.Write(ref _strings, new ReswStrings(shown));
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(shown);
        Switched?.Invoke(this, EventArgs.Empty);
    }
}
