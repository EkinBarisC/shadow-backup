using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>
/// The app's real English resources, read straight from its <c>.resw</c> file (the app reads them through the Windows
/// App SDK resource loader). A key the file lacks fails the test, as it would show nothing in the app.
/// </summary>
internal sealed class ReswStrings : IStrings
{
    private static readonly IReadOnlyDictionary<string, string> English = AppSources.ReadResources(AppSources.EnglishResources);

    public string Text(string key) =>
        English.TryGetValue(key, out var value) ? value : throw new KeyNotFoundException($"No resource '{key}' in {AppSources.EnglishResources}.");
}
