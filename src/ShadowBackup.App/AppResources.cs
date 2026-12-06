using System.Globalization;

using Microsoft.Windows.ApplicationModel.Resources;
using Microsoft.Windows.Globalization;

using ShadowBackup.App.Shell;

using Windows.Foundation;

namespace ShadowBackup.App;

/// <summary>
/// The app's <c>.resw</c> resources in the language it shows, for XAML's <c>x:Uid</c> (the resource manager the app
/// hands XAML, <see cref="Microsoft.UI.Xaml.Application.ResourceManagerRequested"/>) and for code (<see cref="IStrings"/>);
/// and the switch between languages while the app runs (<see cref="ILanguageSwitch"/>).
/// </summary>
/// <remarks>
/// XAML asks for a resource context once and keeps it, so a switch sets the language on every context handed out, and on
/// the one code reads through: from then on, new XAML and new text are in the new language. What is on screen already
/// stays as it was; the app builds its window content again.
/// </remarks>
internal sealed class AppResources : IResourceManager, IStrings, ILanguageSwitch
{
    private const string LanguageQualifier = "Language";

    private readonly ResourceManager _inner = new();
    private readonly CultureInfo _windowsUiCulture = CultureInfo.CurrentUICulture;
    private readonly string _windowsLanguages;
    private readonly Lock _gate = new();
    private readonly List<ResourceContext> _contexts = [];
    private readonly ResourceContext _code;
    private string? _language;
    private bool _overridden;

    /// <summary>Made before any language is applied, so it knows Windows' own (what "follow Windows" goes back to).</summary>
    public AppResources()
    {
        _code = _inner.CreateResourceContext();
        _windowsLanguages = _code.QualifierValues[LanguageQualifier];
    }

    public event EventHandler? Switched;

    event TypedEventHandler<ResourceManager, ResourceNotFoundEventArgs> IResourceManager.ResourceNotFound
    {
        add => _inner.ResourceNotFound += value;
        remove => _inner.ResourceNotFound -= value;
    }

    public ResourceMap MainResourceMap => _inner.MainResourceMap;

    /// <summary>The value of the <c>Language</c> qualifier now: the chosen language, or Windows' languages.</summary>
    private string Qualifier => _language ?? _windowsLanguages;

    public ResourceContext CreateResourceContext()
    {
        var context = _inner.CreateResourceContext();
        lock (_gate)
        {
            context.QualifierValues[LanguageQualifier] = Qualifier;
            // Few, and kept for the app's life: XAML asks once and holds on to its context.
            _contexts.Add(context);
        }

        return context;
    }

    public string Text(string key)
    {
        lock (_gate)
        {
            return _inner.MainResourceMap.TryGetValue("Resources/" + key.Replace('.', '/'), _code)?.ValueAsString ?? string.Empty;
        }
    }

    /// <summary>
    /// Shows the app in <paramref name="language"/> from now on, without telling anyone: at start, before any window or
    /// text is made. Also the language Windows App SDK components use, and the threads' UI culture.
    /// </summary>
    public void Apply(string? language)
    {
        lock (_gate)
        {
            _language = AppLanguage.Supported(language);
            // The override cannot be cleared (an empty one is refused): following Windows again overrides with Windows'
            // display language, for this run only, as an unpackaged app's override is.
            if (_language is not null || _overridden)
            {
                ApplicationLanguages.PrimaryLanguageOverride = _language ?? _windowsUiCulture.Name;
                _overridden = true;
            }

            _code.QualifierValues[LanguageQualifier] = Qualifier;
            foreach (var context in _contexts)
            {
                context.QualifierValues[LanguageQualifier] = Qualifier;
            }
        }

        AppLanguage.ApplyUiCulture(_language, _windowsUiCulture);
    }

    public void Switch(string? language)
    {
        Apply(language);
        Switched?.Invoke(this, EventArgs.Empty);
    }
}
