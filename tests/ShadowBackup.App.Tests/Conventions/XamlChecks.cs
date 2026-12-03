using System.Xml;
using System.Xml.Linq;

namespace ShadowBackup.App.Tests.Conventions;

/// <summary>
/// The app's XAML conventions, as checks over a XAML document's text: every interactive control has an accessible name,
/// no user-visible text is a literal (it comes from a binding or from the <c>.resw</c> through <c>x:Uid</c>), and every
/// <c>x:Uid</c> has resources.
/// </summary>
internal static class XamlChecks
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    /// <summary>Controls a keyboard or Narrator user interacts with, which therefore need a name.</summary>
    private static readonly HashSet<string> InteractiveControls = new(StringComparer.Ordinal)
    {
        "AppBarButton", "AppBarToggleButton", "AutoSuggestBox", "Button", "CalendarDatePicker", "CheckBox", "ComboBox",
        "DatePicker", "DropDownButton", "HyperlinkButton", "ItemsView", "ListView", "GridView", "MenuFlyoutItem",
        "NavigationView", "NavigationViewItem", "NumberBox", "PasswordBox", "RadioButton", "RadioButtons", "RepeatButton",
        "RichEditBox", "Slider", "SplitButton", "TabView", "TextBox", "TimePicker", "ToggleButton", "ToggleSplitButton",
        "ToggleSwitch", "TreeView",
    };

    /// <summary>Properties whose value a user sees or hears.</summary>
    private static readonly HashSet<string> UserVisibleProperties = new(StringComparer.Ordinal)
    {
        "Text", "Content", "Header", "Title", "Message", "PlaceholderText", "Label", "Description", "OnContent", "OffContent",
        "PrimaryButtonText", "SecondaryButtonText", "CloseButtonText", "ToolTipService.ToolTip",
        "AutomationProperties.Name", "AutomationProperties.HelpText", "AutomationProperties.FullDescription",
    };

    /// <summary>The properties that give a control its accessible name, directly or through its <c>x:Uid</c> resources.</summary>
    private static readonly string[] NamingProperties = ["AutomationProperties.Name", "AutomationProperties.LabeledBy", "Content", "Header"];

    private const string AutomationNameResource = "[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name";

    /// <summary>Interactive controls in <paramref name="xaml"/> without an accessible name, as "line: element".</summary>
    public static IEnumerable<string> UnnamedInteractiveControls(string xaml, IReadOnlyDictionary<string, string> resources)
    {
        foreach (var element in Parse(xaml).Descendants().Where(e => InteractiveControls.Contains(e.Name.LocalName)))
        {
            if (!HasAccessibleName(element, resources))
            {
                yield return Describe(element);
            }
        }
    }

    /// <summary>User-visible literals in <paramref name="xaml"/>, as "line: element.Property = value".</summary>
    public static IEnumerable<string> UserVisibleLiterals(string xaml)
    {
        foreach (var element in Parse(xaml).Descendants())
        {
            foreach (var attribute in element.Attributes().Where(a => UserVisibleProperties.Contains(a.Name.LocalName) && IsLiteral(a.Value)))
            {
                yield return $"{Describe(element)}.{attribute.Name.LocalName} = \"{attribute.Value}\"";
            }

            if (element.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value)))
            {
                yield return $"{Describe(element)} contains text \"{string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value)).Trim()}\"";
            }
        }
    }

    /// <summary>The <c>x:Uid</c>s in <paramref name="xaml"/> with no resource in <paramref name="resources"/>.</summary>
    public static IEnumerable<string> UidsWithoutResources(string xaml, IReadOnlyDictionary<string, string> resources) =>
        Parse(xaml).Descendants()
            .Select(element => (Element: element, Uid: (string?)element.Attribute(Xaml + "Uid")))
            .Where(item => item.Uid is not null && !resources.Keys.Any(key => key.StartsWith(item.Uid + ".", StringComparison.Ordinal)))
            .Select(item => $"{Describe(item.Element)} x:Uid=\"{item.Uid}\"");

    private static bool HasAccessibleName(XElement element, IReadOnlyDictionary<string, string> resources)
    {
        if (NamingProperties.Any(property => !string.IsNullOrWhiteSpace((string?)element.Attribute(property))))
        {
            return true;
        }

        if ((string?)element.Attribute(Xaml + "Uid") is { } uid
            && (NamingProperties.Any(property => resources.ContainsKey($"{uid}.{property}")) || resources.ContainsKey($"{uid}.{AutomationNameResource}")))
        {
            return true;
        }

        // Content given as a child: a text block with bound or resource text names the control, as Narrator reads it.
        return element.Elements()
            .Where(child => child.Name.LocalName == "TextBlock")
            .Any(text => !string.IsNullOrWhiteSpace((string?)text.Attribute("Text"))
                || ((string?)text.Attribute(Xaml + "Uid") is { } textUid && resources.ContainsKey($"{textUid}.Text")));
    }

    /// <summary>A value that is not a markup extension (binding, resource) and not empty.</summary>
    private static bool IsLiteral(string value) => !string.IsNullOrWhiteSpace(value) && !value.TrimStart().StartsWith('{');

    private static XDocument Parse(string xaml) => XDocument.Parse(xaml, LoadOptions.SetLineInfo);

    private static string Describe(XElement element) =>
        $"line {((IXmlLineInfo)element).LineNumber}: <{element.Name.LocalName}>";
}
