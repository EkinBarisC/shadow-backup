using Microsoft.UI.Xaml;

namespace ShadowBackup.App.Views;

/// <summary>The small functions every view's <c>{x:Bind local:BindFunctions.Name(...)}</c> shares.</summary>
public static class BindFunctions
{
    /// <summary>The negation of <paramref name="value"/>.</summary>
    public static bool Not(bool value) => !value;

    /// <summary>Collapsed while <paramref name="value"/> holds, visible otherwise.</summary>
    public static Visibility Hidden(bool value) => value ? Visibility.Collapsed : Visibility.Visible;
}
