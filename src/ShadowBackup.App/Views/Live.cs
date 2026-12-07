using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace ShadowBackup.App.Views;

/// <summary>
/// Live regions that Narrator hears. <c>AutomationProperties.LiveSetting</c> only marks an element: WinUI announces it
/// when the app raises <c>LiveRegionChanged</c> on it, which nothing does by itself. <c>local:Live.Region="Polite"</c>
/// (or <c>Assertive</c>) sets the live setting and raises the event whenever a text block's text, or an info bar's title,
/// message or opening, changes to something to say. A static check keeps every live region on this helper.
/// </summary>
public static class Live
{
    public static readonly DependencyProperty RegionProperty = DependencyProperty.RegisterAttached(
        "Region", typeof(AutomationLiveSetting), typeof(Live), new PropertyMetadata(AutomationLiveSetting.Off, OnRegionChanged));

    public static AutomationLiveSetting GetRegion(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (AutomationLiveSetting)element.GetValue(RegionProperty);
    }

    public static void SetRegion(DependencyObject element, AutomationLiveSetting value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(RegionProperty, value);
    }

    private static void OnRegionChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        AutomationProperties.SetLiveSetting(element, (AutomationLiveSetting)e.NewValue);
        if ((AutomationLiveSetting)e.OldValue != AutomationLiveSetting.Off)
        {
            // Already watched.
            return;
        }

        switch (element)
        {
            case TextBlock text:
                text.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => AnnounceIf(text, text.Text.Length > 0));
                break;
            case InfoBar bar:
                void Changed(DependencyObject sender, DependencyProperty property) =>
                    AnnounceIf(bar, bar.IsOpen && (!string.IsNullOrEmpty(bar.Title) || !string.IsNullOrEmpty(bar.Message)));
                bar.RegisterPropertyChangedCallback(InfoBar.TitleProperty, Changed);
                bar.RegisterPropertyChangedCallback(InfoBar.MessageProperty, Changed);
                bar.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, Changed);
                break;
            default:
                throw new NotSupportedException($"Live.Region watches a TextBlock or an InfoBar, not a {element.GetType().Name}.");
        }
    }

    /// <summary>Raises <c>LiveRegionChanged</c> on <paramref name="element"/>, when it has something to say and someone listens.</summary>
    private static void AnnounceIf(FrameworkElement element, bool hasSomethingToSay)
    {
        if (!hasSomethingToSay || element.Visibility != Visibility.Visible || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            return;
        }

        var peer = FrameworkElementAutomationPeer.FromElement(element) ?? FrameworkElementAutomationPeer.CreatePeerForElement(element);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
