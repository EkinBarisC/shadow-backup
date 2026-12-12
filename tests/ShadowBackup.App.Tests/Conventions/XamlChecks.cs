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
        "AppBarButton", "AppBarToggleButton", "AutoSuggestBox", "BreadcrumbBar", "Button", "CalendarDatePicker", "CheckBox",
        "ComboBox", "DatePicker", "DropDownButton", "Expander", "FlipView", "GridView", "HyperlinkButton", "ItemsView",
        "ListBox", "ListView", "MenuBarItem", "MenuFlyoutItem", "MenuFlyoutSubItem", "NavigationView", "NavigationViewItem",
        "NumberBox", "PasswordBox", "PipsPager", "RadioButton", "RadioButtons", "RadioMenuFlyoutItem", "RatingControl",
        "RepeatButton", "RichEditBox", "SelectorBarItem", "Slider", "SplitButton", "TabView", "TabViewItem", "TextBox",
        "TimePicker", "ToggleButton", "ToggleMenuFlyoutItem", "ToggleSplitButton", "ToggleSwitch", "TreeView",
    };

    /// <summary>Indicators Narrator reads as "progress bar" or "busy": they need a name saying what is in progress.</summary>
    private static readonly HashSet<string> ProgressIndicators = new(StringComparer.Ordinal) { "ProgressBar", "ProgressRing" };

    /// <summary>Elements that draw an icon and no text.</summary>
    private static readonly HashSet<string> Icons = new(StringComparer.Ordinal)
    {
        "AnimatedIcon", "BitmapIcon", "FontIcon", "IconSourceElement", "Image", "ImageIcon", "PathIcon", "SymbolIcon",
    };

    /// <summary>Elements that show something by colour and shape only, with no text of their own.</summary>
    private static readonly HashSet<string> Shapes = new(StringComparer.Ordinal) { "Ellipse", "Line", "Path", "Polygon", "Rectangle" };

    /// <summary>Theme brushes that stand for a state (error, warning, success, attention).</summary>
    private static readonly string[] StateBrushWords = ["Critical", "Caution", "Success", "Attention"];

    /// <summary>The properties a colour or brush is set through.</summary>
    private static readonly string[] BrushPropertyEndings = ["Brush", "Color", "Foreground", "Background", "Fill", "Stroke"];

    /// <summary>The end of a bound property name that marks status, progress or error text Narrator must announce.</summary>
    private static readonly System.Text.RegularExpressions.Regex StatusPath =
        new(@"(Error|ErrorMessage|Status|StatusText|Progress|ProgressText|Summary|Result)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private const string ToolTipResource = "[using:Microsoft.UI.Xaml.Controls]ToolTipService.ToolTip";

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
    /// <remarks>
    /// Progress indicators count as controls here. An icon-only button is named only by
    /// <c>AutomationProperties.Name</c> or <c>LabeledBy</c>: its icon has no text for Narrator to read.
    /// </remarks>
    public static IEnumerable<string> UnnamedInteractiveControls(string xaml, IReadOnlyDictionary<string, string> resources)
    {
        foreach (var element in Parse(xaml).Descendants().Where(e => InteractiveControls.Contains(e.Name.LocalName) || ProgressIndicators.Contains(e.Name.LocalName)))
        {
            var named = IsIconOnly(element, resources) ? HasExplicitName(element, resources) : HasAccessibleName(element, resources);
            if (!named)
            {
                yield return Describe(element);
            }
        }
    }

    /// <summary>
    /// Buttons that show only an icon and have no tooltip, as "line: element": a sighted keyboard or mouse user needs the
    /// tooltip to learn what the icon does.
    /// </summary>
    public static IEnumerable<string> IconOnlyButtonsWithoutToolTip(string xaml, IReadOnlyDictionary<string, string> resources) =>
        Parse(xaml).Descendants()
            .Where(element => InteractiveControls.Contains(element.Name.LocalName) && IsIconOnly(element, resources))
            .Where(element => !HasToolTip(element, resources))
            .Select(Describe);

    /// <summary>
    /// Colours not taken from the theme, as "line: element.Property = value": a literal colour, or a
    /// <c>{StaticResource}</c> brush (which does not follow a switch to dark or high contrast). Bindings and
    /// <c>Transparent</c> pass.
    /// </summary>
    public static IEnumerable<string> HardCodedColours(string xaml)
    {
        foreach (var element in Parse(xaml).Descendants())
        {
            foreach (var attribute in element.Attributes().Where(a => a.Name.Namespace == XNamespace.None && IsBrushProperty(a.Name.LocalName)))
            {
                var value = attribute.Value.Trim();
                var themed = value.StartsWith("{ThemeResource", StringComparison.Ordinal) || IsBinding(value) || value == "Transparent";
                if (!themed)
                {
                    yield return $"{Describe(element)}.{attribute.Name.LocalName} = \"{attribute.Value}\"";
                }
            }
        }
    }

    /// <summary>
    /// What breaks keyboard order or hides focus, as "line: element.Property = value": an interactive control taken out
    /// of the tab order outside an item template (a list's items are reached with the arrows instead), any
    /// <c>TabIndex</c> (the order is the document order), and switched-off or zero-width focus visuals.
    /// </summary>
    public static IEnumerable<string> KeyboardAndFocusOffences(string xaml)
    {
        foreach (var element in Parse(xaml).Descendants())
        {
            foreach (var attribute in element.Attributes().Where(a => a.Name.Namespace == XNamespace.None))
            {
                var name = attribute.Name.LocalName;
                var value = attribute.Value.Trim();
                var offence = name switch
                {
                    "IsTabStop" => value == "False" && InteractiveControls.Contains(element.Name.LocalName) && !InItemTemplate(element),
                    "TabIndex" => true,
                    "UseSystemFocusVisuals" => value == "False",
                    "FocusVisualPrimaryThickness" or "FocusVisualSecondaryThickness" => value.Split(',').All(part => part.Trim() == "0"),
                    _ => false,
                };
                if (offence)
                {
                    yield return $"{Describe(element)}.{name} = \"{attribute.Value}\"";
                }
            }
        }
    }

    /// <summary>
    /// Text blocks bound to status, progress or error text (a property ending in Error, Status, Progress, Summary,
    /// Result, ...) that can change (a one-way binding) with no live setting (<c>local:Live.Region</c>) on them or around
    /// them, as "line: element": Narrator would not announce the change. A one-time <c>{x:Bind}</c> in a list item never
    /// changes, so it is not a live region.
    /// </summary>
    public static IEnumerable<string> SilentStatusText(string xaml) =>
        Parse(xaml).Descendants()
            .Where(element => element.Name.LocalName == "TextBlock" && (string?)element.Attribute("Text") is { } text
                && CanChange(text) && BoundPath(text) is { } path && StatusPath.IsMatch(path))
            .Where(element => !element.AncestorsAndSelf().Any(e => ((string?)e.Attribute("AutomationProperties.LiveSetting") ?? (string?)LiveRegion(e)) is { } live && live != "Off"))
            .Select(Describe);

    /// <summary>
    /// Live regions Narrator would never hear, as "line: element: reason". WinUI announces a live region only when the
    /// app raises <c>LiveRegionChanged</c> on it, which <c>local:Live.Region</c> does (and sets the
    /// <c>AutomationProperties.LiveSetting</c> too); a bare <c>AutomationProperties.LiveSetting</c> raises nothing.
    /// <c>Live.Region</c> watches a text block's text and an info bar's title, message and opening, so it goes on those only.
    /// </summary>
    public static IEnumerable<string> UnannouncedLiveRegions(string xaml)
    {
        foreach (var element in Parse(xaml).Descendants())
        {
            if (element.Attribute("AutomationProperties.LiveSetting") is not null)
            {
                yield return $"{Describe(element)}: AutomationProperties.LiveSetting without local:Live.Region";
            }

            if (LiveRegion(element) is not null && element.Name.LocalName is not ("TextBlock" or "InfoBar"))
            {
                yield return $"{Describe(element)}: local:Live.Region on an element it cannot watch (a TextBlock or an InfoBar)";
            }
        }
    }

    /// <summary>
    /// The properties whose default WinUI fills with its own English text (a toggle switch's "On" and "Off", a date
    /// picker's "select a date"), so the app sets them from its resources.
    /// </summary>
    private static readonly Dictionary<string, string[]> BuiltInTextProperties = new(StringComparer.Ordinal)
    {
        ["ToggleSwitch"] = ["OnContent", "OffContent"],
        ["CalendarDatePicker"] = ["PlaceholderText"],
        ["DatePicker"] = ["PlaceholderText"],
    };

    /// <summary>
    /// Controls that would show WinUI's built-in English text, as "line: element.Property": every toggle switch sets
    /// <c>OnContent</c> and <c>OffContent</c>, every date picker <c>PlaceholderText</c>, directly or through its
    /// <c>x:Uid</c>'s resources.
    /// </summary>
    public static IEnumerable<string> BuiltInEnglishText(string xaml, IReadOnlyDictionary<string, string> resources)
    {
        foreach (var element in Parse(xaml).Descendants())
        {
            if (!BuiltInTextProperties.TryGetValue(element.Name.LocalName, out var properties))
            {
                continue;
            }

            var uid = (string?)element.Attribute(Xaml + "Uid");
            foreach (var property in properties)
            {
                var set = element.Attribute(property) is not null || (uid is not null && resources.ContainsKey($"{uid}.{property}"));
                if (!set)
                {
                    yield return $"{Describe(element)}.{property}";
                }
            }
        }
    }

    /// <summary>
    /// What clips text instead of letting it wrap or grow, as "line: element: reason":
    /// <list type="bullet">
    /// <item>a wrapping text block in a horizontal stack panel (which gives it all the width it wants, so it never wraps);</item>
    /// <item>a text block in a grid column of fixed width (use <c>Auto</c> with a <c>MinWidth</c>, so it grows with the text size);</item>
    /// <item>text that is cut short (<c>TextTrimming</c>) with no tooltip to read it whole;</item>
    /// <item>a fixed <c>Width</c> or <c>Height</c> on a user control's root or a flyout's content (use <c>MaxWidth</c>/<c>MaxHeight</c>).</item>
    /// </list>
    /// </summary>
    public static IEnumerable<string> ClippedText(string xaml)
    {
        var document = Parse(xaml);
        foreach (var element in document.Descendants())
        {
            var name = element.Name.LocalName;
            if (name == "TextBlock" && (string?)element.Attribute("TextWrapping") is "Wrap" or "WrapWholeWords"
                && element.Parent is { Name.LocalName: "StackPanel" } stack && (string?)stack.Attribute("Orientation") == "Horizontal")
            {
                yield return $"{Describe(element)}: wraps inside a horizontal StackPanel, so it never wraps";
            }

            if (name == "TextBlock" && FixedColumnWidth(element) is { } width)
            {
                yield return $"{Describe(element)}: in a grid column {width} wide";
            }

            if (name == "TextBlock" && (string?)element.Attribute("TextTrimming") is { } trimming && trimming != "None"
                && element.Attribute("ToolTipService.ToolTip") is null)
            {
                yield return $"{Describe(element)}: trimmed with no tooltip showing the whole text";
            }

            var isRoot = element.Parent is { } parent && (parent == document.Root && parent.Name.LocalName == "UserControl" || parent.Name.LocalName == "Flyout");
            if (isRoot && (IsFixedSize(element.Attribute("Width")) || IsFixedSize(element.Attribute("Height"))))
            {
                yield return $"{Describe(element)}: a fixed size where its content goes (use MaxWidth and MaxHeight)";
            }
        }
    }

    /// <summary>The fixed width of the grid column <paramref name="element"/> sits in, if it does (and spans no other).</summary>
    private static string? FixedColumnWidth(XElement element)
    {
        if (element.Parent is not { Name.LocalName: "Grid" } grid || (int.TryParse((string?)element.Attribute("Grid.ColumnSpan"), out var span) && span > 1))
        {
            return null;
        }

        var columns = grid.Elements().Where(child => child.Name.LocalName == "Grid.ColumnDefinitions").SelectMany(child => child.Elements()).ToList();
        var index = int.TryParse((string?)element.Attribute("Grid.Column"), out var column) ? column : 0;
        return index < columns.Count && IsFixedSize(columns[index].Attribute("Width")) ? (string)columns[index].Attribute("Width")! : null;
    }

    private static bool IsFixedSize(XAttribute? size) =>
        size is not null && double.TryParse(size.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);

    /// <summary>The <c>local:Live.Region</c> attribute of <paramref name="element"/>, if any.</summary>
    private static XAttribute? LiveRegion(XElement element) =>
        element.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "Live.Region" && attribute.Name.NamespaceName == AppViewsNamespace);

    private const string AppViewsNamespace = "using:ShadowBackup.App.Views";

    /// <summary>
    /// Shapes and icons coloured by a state brush (or a bound one) with no name and no text beside them, as
    /// "line: element": the state would be told by colour alone.
    /// </summary>
    public static IEnumerable<string> ColourOnlyState(string xaml) =>
        Parse(xaml).Descendants()
            .Where(element => Shapes.Contains(element.Name.LocalName) || Icons.Contains(element.Name.LocalName))
            .Where(element => element.Attributes().Any(a => a.Name.Namespace == XNamespace.None && IsBrushProperty(a.Name.LocalName) && IsStateColour(a.Value)))
            .Where(element => element.Attribute("AutomationProperties.Name") is null && element.Attribute(Xaml + "Uid") is null)
            .Where(element => element.Parent is null || !element.Parent.Elements().Any(sibling => sibling.Name.LocalName == "TextBlock"))
            .Select(Describe);

    private static bool IsIconOnly(XElement element, IReadOnlyDictionary<string, string> resources)
    {
        var uid = (string?)element.Attribute(Xaml + "Uid");
        bool HasResource(string property) => uid is not null && resources.ContainsKey($"{uid}.{property}");

        if (element.Name.LocalName is "AppBarButton" or "AppBarToggleButton")
        {
            return element.Attribute("Label") is null && !HasResource("Label") && element.Attribute("Content") is null && !HasResource("Content");
        }

        if (element.Attribute("Content") is not null || HasResource("Content"))
        {
            return false;
        }

        // Content is the child elements that are not property elements (Button.Flyout), or what Button.Content holds.
        var content = element.Elements()
            .SelectMany(child => child.Name.LocalName == element.Name.LocalName + ".Content" ? child.Elements() : [child])
            .Where(child => !child.Name.LocalName.Contains('.', StringComparison.Ordinal))
            .ToList();
        return content.Count > 0 && content.All(child => Icons.Contains(child.Name.LocalName));
    }

    private static bool HasExplicitName(XElement element, IReadOnlyDictionary<string, string> resources) =>
        !string.IsNullOrWhiteSpace((string?)element.Attribute("AutomationProperties.Name"))
        || !string.IsNullOrWhiteSpace((string?)element.Attribute("AutomationProperties.LabeledBy"))
        || ((string?)element.Attribute(Xaml + "Uid") is { } uid && resources.ContainsKey($"{uid}.{AutomationNameResource}"));

    private static bool HasToolTip(XElement element, IReadOnlyDictionary<string, string> resources) =>
        !string.IsNullOrWhiteSpace((string?)element.Attribute("ToolTipService.ToolTip"))
        || element.Elements().Any(child => child.Name.LocalName == "ToolTipService.ToolTip")
        || ((string?)element.Attribute(Xaml + "Uid") is { } uid && resources.ContainsKey($"{uid}.{ToolTipResource}"));

    private static bool IsBrushProperty(string name) =>
        BrushPropertyEndings.Any(ending => name.EndsWith(ending, StringComparison.Ordinal));

    private static bool IsStateColour(string value) =>
        IsBinding(value) || StateBrushWords.Any(word => value.Contains(word, StringComparison.Ordinal));

    private static bool IsBinding(string value)
    {
        var trimmed = value.TrimStart();
        return trimmed.StartsWith("{x:Bind", StringComparison.Ordinal) || trimmed.StartsWith("{Binding", StringComparison.Ordinal)
            || trimmed.StartsWith("{TemplateBinding", StringComparison.Ordinal);
    }

    /// <summary>The property path of a <c>{x:Bind}</c> or <c>{Binding}</c> (its last segment); <see langword="null"/> for anything else or a function call.</summary>
    private static string? BoundPath(string? value)
    {
        if (value is null || !IsBinding(value))
        {
            return null;
        }

        var body = value.Trim().TrimStart('{').TrimEnd('}');
        var space = body.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0)
        {
            return null;
        }

        var path = body[(space + 1)..].Split(',')[0].Trim();
        if (path.StartsWith("Path=", StringComparison.Ordinal))
        {
            path = path["Path=".Length..];
        }

        return path.Length == 0 || path.Contains('(', StringComparison.Ordinal) || path.Contains('=', StringComparison.Ordinal)
            ? null
            : path[(path.LastIndexOf('.') + 1)..];
    }

    /// <summary>A <c>{Binding}</c> (one-way by default) or an <c>{x:Bind}</c> with <c>Mode=OneWay</c> or <c>TwoWay</c>.</summary>
    private static bool CanChange(string value) =>
        value.TrimStart().StartsWith("{Binding", StringComparison.Ordinal)
        || value.Contains("Mode=OneWay", StringComparison.Ordinal) || value.Contains("Mode=TwoWay", StringComparison.Ordinal);

    private static bool InItemTemplate(XElement element) => element.Ancestors().Any(ancestor => ancestor.Name.LocalName == "DataTemplate");

    /// <summary>User-visible literals in <paramref name="xaml"/>, as "line: element.Property = value".</summary>
    public static IEnumerable<string> UserVisibleLiterals(string xaml)
    {
        foreach (var element in Parse(xaml).Descendants())
        {
            foreach (var attribute in element.Attributes().Where(a => UserVisibleProperties.Contains(a.Name.LocalName) && IsLiteral(a.Value)))
            {
                yield return $"{Describe(element)}.{attribute.Name.LocalName} = \"{attribute.Value}\"";
            }

            if (!IsColourResource(element) && element.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value)))
            {
                yield return $"{Describe(element)} contains text \"{string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value)).Trim()}\"";
            }
        }
    }

    /// <summary>A keyed <c>&lt;Color&gt;</c> resource: its text is a colour value, not something a user reads.</summary>
    private static bool IsColourResource(XElement element) => element.Name.LocalName == "Color" && element.Attribute(Xaml + "Key") is not null;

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

    /// <summary>The prefix of the app's own theme keys; every other key (WinUI's, the system accent's) is left alone.</summary>
    private const string AppThemeKeyPrefix = "App";

    private static readonly System.Text.RegularExpressions.Regex ThemeResourceReference =
        new(@"\{ThemeResource\s+(?:ResourceKey\s*=\s*)?(\w+)\s*\}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The keys of each theme dictionary (<c>Light</c>, <c>Dark</c>, <c>HighContrast</c>...) in <paramref name="themeXaml"/>, by theme.</summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> ThemeDictionaryKeys(string themeXaml) =>
        Parse(themeXaml).Descendants()
            .Where(element => element.Name.LocalName == "ResourceDictionary.ThemeDictionaries")
            .SelectMany(themes => themes.Elements())
            .ToDictionary(
                theme => (string)theme.Attribute(Xaml + "Key")!,
                theme => (IReadOnlySet<string>)theme.Elements().Select(entry => (string?)entry.Attribute(Xaml + "Key")).OfType<string>().ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);

    /// <summary>
    /// The app's theme keys (prefixed <c>App</c>) some theme dictionary lacks, as "key: missing from Theme, ...": a key
    /// in one theme only falls back to WinUI's default, or fails, in the others.
    /// </summary>
    public static IReadOnlyList<string> ThemeKeyGaps(IReadOnlyDictionary<string, IReadOnlySet<string>> themes) =>
        [.. themes.Values.SelectMany(keys => keys)
            .Where(key => key.StartsWith(AppThemeKeyPrefix, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(key => (key, missing: themes.Where(theme => !theme.Value.Contains(key)).Select(theme => theme.Key).Order(StringComparer.Ordinal).ToList()))
            .Where(gap => gap.missing.Count > 0)
            .Select(gap => $"{gap.key}: missing from {string.Join(", ", gap.missing)}")];

    /// <summary>
    /// <c>{ThemeResource App...}</c> references in <paramref name="xaml"/> to a key some theme dictionary lacks, as
    /// "line: element.Property = value: not in Theme, ...".
    /// </summary>
    public static IEnumerable<string> MissingThemeResources(string xaml, IReadOnlyDictionary<string, IReadOnlySet<string>> themes)
    {
        foreach (var element in Parse(xaml).Descendants())
        {
            foreach (var attribute in element.Attributes())
            {
                foreach (System.Text.RegularExpressions.Match reference in ThemeResourceReference.Matches(attribute.Value))
                {
                    var key = reference.Groups[1].Value;
                    if (!key.StartsWith(AppThemeKeyPrefix, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var missing = themes.Where(theme => !theme.Value.Contains(key)).Select(theme => theme.Key).Order(StringComparer.Ordinal).ToList();
                    if (missing.Count > 0)
                    {
                        yield return $"{Describe(element)}.{attribute.Name.LocalName} = \"{attribute.Value}\": not in {string.Join(", ", missing)}";
                    }
                }
            }
        }
    }

    private static XDocument Parse(string xaml) => XDocument.Parse(xaml, LoadOptions.SetLineInfo);

    private static string Describe(XElement element) =>
        $"line {((IXmlLineInfo)element).LineNumber}: <{element.Name.LocalName}>";
}
