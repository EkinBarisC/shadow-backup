using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>
/// The app's real resources in one language, read straight from its <c>.resw</c> file (the app reads them through the
/// Windows App SDK resource loader). A key the file lacks fails the test, as it would show nothing in the app.
/// </summary>
internal sealed class ReswStrings(string language = AppLanguage.English) : IStrings
{
    private static readonly IReadOnlyDictionary<string, string> English = AppSources.ReadResources(AppSources.EnglishResources);

    private static readonly IReadOnlyDictionary<string, string> Turkish = AppSources.ReadResources(AppSources.TurkishResources);

    private readonly IReadOnlyDictionary<string, string> _resources = language switch
    {
        AppLanguage.English => English,
        AppLanguage.Turkish => Turkish,
        _ => throw new ArgumentException($"The app has no '{language}' resources.", nameof(language)),
    };

    public string Text(string key) =>
        _resources.TryGetValue(key, out var value) ? value : throw new KeyNotFoundException($"No resource '{key}' in the {language} resources.");
}
