namespace ShadowBackup.App.ViewModels;

/// <summary>The screens of the app, in navigation order.</summary>
public enum PageKind
{
    Home,
    Plans,
    Repositories,
    Restore,
    Activity,
    Settings,
}

/// <summary>
/// What the app is asked to do when it is activated by a toast click: the toast's activation argument, written and read
/// here ("page=Settings&amp;test"), so every toast opens the screen it is about.
/// </summary>
public sealed record AppActivation(PageKind Page, bool IsTestNotification = false)
{
    private const string PageKey = "page=";
    private const string TestMarker = "test";

    /// <summary>The activation argument for a toast.</summary>
    public override string ToString() => IsTestNotification ? $"{PageKey}{Page}&{TestMarker}" : $"{PageKey}{Page}";

    /// <summary>The activation in <paramref name="argument"/>; <see langword="null"/> when it names nothing the app knows.</summary>
    public static AppActivation? Parse(string? argument)
    {
        if (string.IsNullOrEmpty(argument))
        {
            return null;
        }

        var parts = argument.Split('&');
        var page = parts.FirstOrDefault(part => part.StartsWith(PageKey, StringComparison.Ordinal));
        return page is not null && Enum.TryParse<PageKind>(page[PageKey.Length..], ignoreCase: false, out var kind) && Enum.IsDefined(kind)
            ? new AppActivation(kind, parts.Contains(TestMarker, StringComparer.Ordinal))
            : null;
    }
}
