using System.Reflection;

using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests.Conventions;

/// <summary>
/// The static checks on the app: accessibility names in XAML, no user-visible literals in XAML or ViewModels, and every
/// resource in both English and Turkish. Each check is also shown to catch a sample offence, so a passing run means
/// something.
/// </summary>
public sealed class StaticCheckTests
{
    private static readonly IReadOnlyDictionary<string, string> English = AppSources.ReadResources(AppSources.EnglishResources);

    [Fact]
    public void Every_interactive_control_in_the_app_has_an_accessible_name()
    {
        var offences = AppSources.XamlFiles
            .SelectMany(file => XamlChecks.UnnamedInteractiveControls(File.ReadAllText(file), English).Select(offence => $"{Path.GetFileName(file)} {offence}"))
            .ToList();

        Assert.True(offences.Count == 0, "Interactive controls without an accessible name:\n" + string.Join('\n', offences));
    }

    [Fact]
    public void Every_icon_only_button_in_the_app_has_a_tooltip()
    {
        AssertNone(file => XamlChecks.IconOnlyButtonsWithoutToolTip(File.ReadAllText(file), English), "Icon-only buttons without a tooltip");
    }

    [Fact]
    public void The_app_XAML_uses_theme_resources_only_so_high_contrast_works()
    {
        var offences = AppSources.ViewXamlFiles
            .SelectMany(file => XamlChecks.HardCodedColours(File.ReadAllText(file)).Select(offence => $"{Path.GetFileName(file)} {offence}"))
            .ToList();

        Assert.True(offences.Count == 0, "Colours not from a {ThemeResource} (high contrast and dark theme need theme brushes):\n" + string.Join('\n', offences));
    }

    [Fact]
    public void The_app_theme_has_light_dark_and_high_contrast_dictionaries_with_the_same_app_keys()
    {
        var themes = XamlChecks.ThemeDictionaryKeys(File.ReadAllText(AppSources.ThemeFile));

        Assert.Equal(["Dark", "HighContrast", "Light"], themes.Keys.Order(StringComparer.Ordinal));
        var gaps = XamlChecks.ThemeKeyGaps(themes);
        Assert.True(gaps.Count == 0, $"App theme keys missing from a theme dictionary in {AppSources.ThemeFile}:\n" + string.Join('\n', gaps));
    }

    [Fact]
    public void The_tray_icon_is_drawn_in_the_themes_light_and_dark_colours()
    {
        var offences = TrayArtChecks.ColourMismatches(File.ReadAllText(AppSources.TrayIconArtFile), File.ReadAllText(AppSources.ThemeFile));

        Assert.True(offences.Count == 0, "Tray icon colours that differ from the theme's brushes:\n" + string.Join('\n', offences));
    }

    [Fact]
    public void The_tray_colour_check_catches_a_colour_that_drifted_from_the_theme()
    {
        const string Art = """
            private const uint AccentLight = 0x0B6E5E;
            private const uint AccentDark = 0x4FC3A9;
            private const uint PendingLight = 0x8A939C;
            """;
        const string Theme = """
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <ResourceDictionary.ThemeDictionaries>
                <ResourceDictionary x:Key="Light">
                  <SolidColorBrush x:Key="AppAccentBrush" Color="#FF0B6E5E" />
                </ResourceDictionary>
                <ResourceDictionary x:Key="Dark">
                  <SolidColorBrush x:Key="AppAccentBrush" Color="#FF4FC3A8" />
                </ResourceDictionary>
              </ResourceDictionary.ThemeDictionaries>
            </ResourceDictionary>
            """;

        Assert.Equal(
            ["AccentDark = #4FC3A9: AppAccentBrush in Dark is #4FC3A8", "PendingLight = #8A939C: AppPendingBrush in Light is missing"],
            TrayArtChecks.ColourMismatches(Art, Theme));
    }

    [Fact]
    public void The_app_icon_holds_every_size_windows_asks_for_in_32_bit()
    {
        var offences = IconChecks.MissingImages(File.ReadAllBytes(AppSources.AppIconFile), AppIconSizes);

        Assert.True(offences.Count == 0, $"App icon images missing or not 32-bit in {AppSources.AppIconFile}:\n" + string.Join('\n', offences));
    }

    [Fact]
    public void The_app_icon_check_catches_a_missing_size_and_an_image_below_32_bit()
    {
        // A 16 px DIB at 8 bits and a 32 px RGBA PNG, read by their own headers.
        byte[] dib = [40, 0, 0, 0, 16, 0, 0, 0, 32, 0, 0, 0, 1, 0, 8, 0];
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0, 32, 0, 0, 0, 32, 8, 6, 0, 0, 0];
        var ico = new List<byte> { 0, 0, 1, 0, 2, 0 };
        ico.AddRange(IconDirectoryEntry(16, dib.Length, 6 + 32));
        ico.AddRange(IconDirectoryEntry(32, png.Length, 6 + 32 + dib.Length));
        ico.AddRange(dib);
        ico.AddRange(png);

        Assert.Equal(["16 px: 8-bit", "48 px: missing"], IconChecks.MissingImages([.. ico], [16, 32, 48]));
    }

    [Fact]
    public void The_accent_and_the_text_on_it_read_at_4_5_to_1_in_light_and_dark()
    {
        var offences = AccentContrastChecks.ContrastShortfalls(File.ReadAllText(AppSources.ThemeFile));

        Assert.True(offences.Count == 0, "Accent colour pairs below 4.5:1 contrast:\n" + string.Join('\n', offences));
    }

    [Fact]
    public void The_accent_contrast_check_catches_a_pair_below_4_5_to_1()
    {
        var theme = ThemeWithPassingLight("""
            <ResourceDictionary x:Key="Dark">
              <SolidColorBrush x:Key="AppCanvasBrush" Color="#FF202326" />
              <SolidColorBrush x:Key="AppCardBrush" Color="#FF272A2E" />
              <SolidColorBrush x:Key="AppAccentBrush" Color="#FFA3A6FF" />
              <SolidColorBrush x:Key="AppTextOnAccentBrush" Color="#FFFFFFFF" />
            </ResourceDictionary>
            """);

        Assert.Equal(
            ["AppTextOnAccentBrush (#FFFFFF) on AppAccentBrush (#A3A6FF) in Dark is 2.22:1"],
            AccentContrastChecks.ContrastShortfalls(theme));
    }

    [Fact]
    public void The_accent_contrast_check_names_a_missing_brush()
    {
        var theme = ThemeWithPassingLight(darkDictionary: "");

        Assert.Equal(
            [
                "AppTextOnAccentBrush on AppAccentBrush in Dark: a brush is missing",
                "AppAccentBrush on AppCardBrush in Dark: a brush is missing",
                "AppAccentBrush on AppCanvasBrush in Dark: a brush is missing",
            ],
            AccentContrastChecks.ContrastShortfalls(theme));
    }

    [Fact]
    public void Every_app_ThemeResource_the_app_uses_is_in_every_theme_dictionary()
    {
        var themes = XamlChecks.ThemeDictionaryKeys(File.ReadAllText(AppSources.ThemeFile));

        AssertNone(file => XamlChecks.MissingThemeResources(File.ReadAllText(file), themes), "App ThemeResource keys missing from a theme dictionary");
    }

    [Fact]
    public void The_theme_key_check_catches_a_key_missing_from_one_theme_dictionary_and_a_view_using_it()
    {
        const string Theme = """
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <ResourceDictionary.ThemeDictionaries>
                <ResourceDictionary x:Key="Light">
                  <Color x:Key="AppCardColor">#FFFFFFFF</Color>
                  <SolidColorBrush x:Key="AppCardBrush" Color="{ThemeResource AppCardColor}" />
                  <Color x:Key="SystemAccentColor">#FF0B6E5E</Color>
                </ResourceDictionary>
                <ResourceDictionary x:Key="Dark">
                  <Color x:Key="AppCardColor">#FF272A2E</Color>
                </ResourceDictionary>
              </ResourceDictionary.ThemeDictionaries>
            </ResourceDictionary>
            """;
        const string View = """
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Border Background="{ThemeResource AppCardBrush}" />
              <Border Background="{ThemeResource AppCardColor}" BorderBrush="{ThemeResource CardStrokeColorDefaultBrush}" />
              <Border Background="{ThemeResource AppMissingBrush}" />
            </StackPanel>
            """;

        var themes = XamlChecks.ThemeDictionaryKeys(Theme);

        Assert.Equal(["AppCardBrush: missing from Dark"], XamlChecks.ThemeKeyGaps(themes));
        Assert.Equal(
            [
                "line 2: <Border>.Background = \"{ThemeResource AppCardBrush}\": not in Dark",
                "line 4: <Border>.Background = \"{ThemeResource AppMissingBrush}\": not in Dark, Light",
            ],
            XamlChecks.MissingThemeResources(View, themes));
    }

    [Fact]
    public void Every_control_in_the_app_is_in_the_tab_order_with_visible_focus()
    {
        AssertNone(file => XamlChecks.KeyboardAndFocusOffences(File.ReadAllText(file)), "Keyboard order or focus visuals overridden");
    }

    [Fact]
    public void Status_progress_and_error_text_in_the_app_is_a_live_region()
    {
        AssertNone(file => XamlChecks.SilentStatusText(File.ReadAllText(file)), "Status, progress or error text Narrator does not announce (set local:Live.Region)");
    }

    [Fact]
    public void Every_live_region_in_the_app_is_announced()
    {
        AssertNone(file => XamlChecks.UnannouncedLiveRegions(File.ReadAllText(file)), "Live regions Narrator never hears (use local:Live.Region, which raises LiveRegionChanged)");
    }

    [Fact]
    public void The_live_region_check_wants_Live_Region_on_a_text_block_or_an_info_bar()
    {
        const string Xaml = """
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" xmlns:local="using:ShadowBackup.App.Views">
              <TextBlock AutomationProperties.LiveSetting="Polite" Text="{x:Bind ViewModel.Status, Mode=OneWay}" />
              <TextBlock local:Live.Region="Polite" Text="{x:Bind ViewModel.Status, Mode=OneWay}" />
              <InfoBar local:Live.Region="Assertive" Message="{x:Bind ViewModel.Error, Mode=OneWay}" />
              <StackPanel local:Live.Region="Polite"><TextBlock Text="{x:Bind ViewModel.Files, Mode=OneWay}" /></StackPanel>
            </StackPanel>
            """;

        Assert.Equal(
            [
                "line 2: <TextBlock>: AutomationProperties.LiveSetting without local:Live.Region",
                "line 5: <StackPanel>: local:Live.Region on an element it cannot watch (a TextBlock or an InfoBar)",
            ],
            XamlChecks.UnannouncedLiveRegions(Xaml));
        Assert.Empty(XamlChecks.SilentStatusText(Xaml));
    }

    [Fact]
    public void No_control_in_the_app_shows_WinUIs_built_in_English_text()
    {
        AssertNone(file => XamlChecks.BuiltInEnglishText(File.ReadAllText(file), English), "Controls showing WinUI's own English text (set it through x:Uid)");
    }

    [Fact]
    public void The_built_in_text_check_wants_toggle_switches_and_date_pickers_to_say_their_text_in_the_apps_language()
    {
        var resources = new Dictionary<string, string>
        {
            ["Startup.Header"] = "Start at sign-in",
            ["Startup.OnContent"] = "On",
            ["Startup.OffContent"] = "Off",
            ["From.Header"] = "From",
            ["To.PlaceholderText"] = "Select a date",
        };
        const string Xaml = """
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <ToggleSwitch x:Uid="Startup" />
              <ToggleSwitch Header="{x:Bind Label}" OnContent="{x:Bind On}" />
              <CalendarDatePicker x:Uid="From" />
              <CalendarDatePicker x:Uid="To" />
            </StackPanel>
            """;

        Assert.Equal(["line 3: <ToggleSwitch>.OffContent", "line 4: <CalendarDatePicker>.PlaceholderText"], XamlChecks.BuiltInEnglishText(Xaml, resources));
    }

    [Fact]
    public void No_text_in_the_app_is_clipped_where_it_could_wrap_or_grow()
    {
        AssertNone(file => XamlChecks.ClippedText(File.ReadAllText(file)), "Text that clips at a narrow width, in a long translation or at a large text size");
    }

    [Fact]
    public void The_clipping_check_catches_text_that_cannot_wrap_or_grow()
    {
        const string Xaml = """
            <UserControl xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <StackPanel Width="680">
                <StackPanel Orientation="Horizontal"><TextBlock TextWrapping="Wrap" Text="{x:Bind A}" /></StackPanel>
                <StackPanel><TextBlock TextWrapping="Wrap" Text="{x:Bind B}" /></StackPanel>
                <Grid>
                  <Grid.ColumnDefinitions><ColumnDefinition Width="32" /><ColumnDefinition Width="Auto" /><ColumnDefinition Width="100" /></Grid.ColumnDefinitions>
                  <Button Content="{x:Bind C}" />
                  <TextBlock Grid.Column="1" Text="{x:Bind D}" />
                  <TextBlock Grid.Column="2" Text="{x:Bind E}" />
                </Grid>
                <TextBlock TextTrimming="CharacterEllipsis" Text="{x:Bind F}" />
                <TextBlock TextTrimming="CharacterEllipsis" Text="{x:Bind G}" ToolTipService.ToolTip="{x:Bind G}" />
                <Button><Button.Flyout><Flyout><Grid Height="560" /></Flyout></Button.Flyout></Button>
              </StackPanel>
            </UserControl>
            """;

        Assert.Equal(
            [
                "line 2: <StackPanel>: a fixed size where its content goes (use MaxWidth and MaxHeight)",
                "line 3: <TextBlock>: wraps inside a horizontal StackPanel, so it never wraps",
                "line 9: <TextBlock>: in a grid column 100 wide",
                "line 11: <TextBlock>: trimmed with no tooltip showing the whole text",
                "line 13: <Grid>: a fixed size where its content goes (use MaxWidth and MaxHeight)",
            ],
            XamlChecks.ClippedText(Xaml));
    }

    [Fact]
    public void No_state_in_the_app_is_shown_by_colour_alone()
    {
        AssertNone(file => XamlChecks.ColourOnlyState(File.ReadAllText(file)), "State shown by colour alone (add text or an accessible name)");
    }

    [Fact]
    public void The_app_XAML_has_no_user_visible_string_literals()
    {
        var offences = AppSources.XamlFiles
            .SelectMany(file => XamlChecks.UserVisibleLiterals(File.ReadAllText(file)).Select(offence => $"{Path.GetFileName(file)} {offence}"))
            .ToList();

        Assert.True(offences.Count == 0, "User-visible literals in XAML (use x:Uid and Resources.resw):\n" + string.Join('\n', offences));
    }

    [Fact]
    public void Every_x_Uid_in_the_app_has_English_resources()
    {
        var offences = AppSources.XamlFiles
            .SelectMany(file => XamlChecks.UidsWithoutResources(File.ReadAllText(file), English).Select(offence => $"{Path.GetFileName(file)} {offence}"))
            .ToList();

        Assert.True(offences.Count == 0, "x:Uid without resources:\n" + string.Join('\n', offences));
    }

    [Fact]
    public void The_ViewModels_have_no_user_visible_string_literals()
    {
        var offences = AppSources.ViewModelFiles
            .SelectMany(file => ViewModelSourceChecks.UserVisibleLiterals(File.ReadAllText(file)).Select(offence => $"{Path.GetFileName(file)} {offence}"))
            .ToList();

        Assert.True(offences.Count == 0, "User-visible literals in ViewModels (use IStrings and Resources.resw):\n" + string.Join('\n', offences));
    }

    [Fact]
    public void Every_resource_key_the_ViewModels_name_exists_in_English()
    {
        var keys = AppSources.ViewModelFiles.SelectMany(file => ViewModelSourceChecks.ResourceKeys(File.ReadAllText(file))).Distinct().ToList();

        Assert.NotEmpty(keys);
        Assert.All(keys, key => Assert.True(English.ContainsKey(key), $"No resource '{key}' in {AppSources.EnglishResources}."));
    }

    [Fact]
    public void No_function_binding_in_the_app_takes_an_argument_that_can_be_null()
    {
        AssertNone(
            file => FunctionBindingChecks.NullableArguments(File.ReadAllText(file), AppSources.CodeBehindOf, AppSources.ResolveType),
            "x:Bind function arguments that can be null (the generated code then stops calling the function, and its target keeps a stale value)");
    }

    [Fact]
    public void The_function_binding_check_catches_arguments_that_can_be_null()
    {
        const string CodeBehind = """
            public sealed partial class SamplePage
            {
                public static Visibility Shown(object? pane) => default;
                public static bool HasText(string text) => false;
                public static bool Not(bool value) => !value;
                public static Visibility ShownFor(SidePanel panel) => default;
                public static double Value(PasswordStrength strength) => 0;
                public static bool Maybe(bool? value) => false;
            }
            """;
        const string Xaml = """
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" xmlns:local="using:Sample">
              <Grid Visibility="{x:Bind local:SamplePage.Shown(ViewModel.Editor), Mode=OneWay}" />
              <InfoBar IsOpen="{x:Bind local:SamplePage.HasText(ViewModel.Error), Mode=OneWay}" />
              <Button IsEnabled="{x:Bind local:SamplePage.Not(ViewModel.Editor.IsSaving), Mode=OneWay}" />
              <Button IsEnabled="{x:Bind local:SamplePage.Not(ViewModel.Editor.IsSaving), Mode=OneWay, FallbackValue=False}" />
              <Button IsEnabled="{x:Bind local:SamplePage.Not(ViewModel.IsBusy), Mode=OneWay}" />
              <Grid Visibility="{x:Bind local:SamplePage.ShownFor(ViewModel.SidePanel), Mode=OneWay}" />
              <ProgressBar Value="{x:Bind local:SamplePage.Value(ViewModel.Strength), Mode=OneWay}" />
              <CheckBox IsEnabled="{x:Bind local:SamplePage.Maybe(ViewModel.Choice), Mode=OneWay}" />
              <TextBlock Text="{x:Bind local:Elsewhere.Format(Size)}" />
              <TextBlock Text="{x:Bind ViewModel.Format(Size)}" />
              <ListView><ListView.ItemTemplate><DataTemplate>
                <Button Visibility="{x:Bind local:SamplePage.Not(IsPaused)}" IsEnabled="{x:Bind local:SamplePage.Not(Actions.IsBusy)}" />
              </DataTemplate></ListView.ItemTemplate></ListView>
            </StackPanel>
            """;
        var types = new Dictionary<string, Type>
        {
            ["SidePanel"] = typeof(DayOfWeek),
            ["PasswordStrength"] = typeof(PasswordStrength),
        };

        var offences = FunctionBindingChecks.NullableArguments(
            Xaml,
            name => name == "SamplePage" ? CodeBehind : null,
            name => types.GetValueOrDefault(name));

        Assert.Equal(
            [
                "line 2: <Grid>.Visibility: SamplePage.Shown's parameter pane (object?) can be null; bind a non-null value type (a bool, an enum)",
                "line 3: <InfoBar>.IsOpen: SamplePage.HasText's parameter text (string) can be null; bind a non-null value type (a bool, an enum)",
                "line 4: <Button>.IsEnabled: ViewModel.Editor.IsSaving goes through an object that can be null; give the binding a FallbackValue",
                "line 9: <CheckBox>.IsEnabled: SamplePage.Maybe's parameter value (bool?) can be null; bind a non-null value type (a bool, an enum)",
                "line 10: <TextBlock>.Text: no code-behind for Elsewhere",
                "line 11: <TextBlock>.Text: a function binding that is not a static local: function",
                "line 13: <Button>.IsEnabled: Actions.IsBusy goes through an object that can be null; give the binding a FallbackValue",
            ],
            offences);
    }

    private static void AssertNone(Func<string, IEnumerable<string>> check, string what)
    {
        var offences = AppSources.XamlFiles.SelectMany(file => check(file).Select(offence => $"{Path.GetFileName(file)} {offence}")).ToList();
        Assert.True(offences.Count == 0, what + ":\n" + string.Join('\n', offences));
    }

    [Fact]
    public void Every_resource_exists_in_both_English_and_Turkish_with_the_same_placeholders()
    {
        var turkish = AppSources.ReadResources(AppSources.TurkishResources);

        var offences = ResourceChecks.Differences(English, turkish);

        Assert.True(offences.Count == 0, $"English ({AppSources.EnglishResources}) and Turkish ({AppSources.TurkishResources}) resources differ:\n" + string.Join('\n', offences));
    }

    [Fact]
    public void No_English_or_Turkish_UI_string_asks_the_user_a_question()
    {
        var turkish = AppSources.ReadResources(AppSources.TurkishResources);

        var offences = ResourceChecks.Questions(English).Select(key => $"English {key}")
            .Concat(ResourceChecks.Questions(turkish).Select(key => $"Turkish {key}"))
            .ToList();

        Assert.True(offences.Count == 0, "UI strings that ask a question (state what will happen, and name the action on the buttons):\n" + string.Join('\n', offences));
    }

    [Fact]
    public void The_question_check_catches_a_string_ending_in_a_question_mark_and_accepts_one_inside_a_sentence()
    {
        var resources = new Dictionary<string, string>
        {
            ["Title"] = "Delete this plan?",
            ["Spaced"] = "Planı silinsin mi? ",
            ["Wildcards"] = "* and ? match any characters.",
            ["Statement"] = "Delete plan",
        };

        Assert.Equal(["Title", "Spaced"], ResourceChecks.Questions(resources));
    }

    [Fact]
    public void The_Turkish_strings_name_the_tray_app_after_the_notification_area_as_Windows_does()
    {
        var turkish = AppSources.ReadResources(AppSources.TurkishResources);

        var mentions = English
            .Where(entry => entry.Value.Contains("tray app", StringComparison.OrdinalIgnoreCase) || entry.Value.Contains("notification area", StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Key)
            .ToList();

        Assert.NotEmpty(mentions);
        Assert.All(mentions, key => Assert.Contains("bildirim alan", turkish[key], StringComparison.Ordinal));
        Assert.DoesNotContain(turkish, entry => entry.Value.Contains("tepsi", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Every_service_warning_and_error_code_has_an_English_and_a_Turkish_text()
    {
        var turkish = AppSources.ReadResources(AppSources.TurkishResources);

        Assert.NotEmpty(ServiceMessageCodes.All);
        Assert.All(ServiceMessageCodes.All, code =>
        {
            Assert.True(English.ContainsKey(ServiceText.KeyOf(code)), $"No English resource '{ServiceText.KeyOf(code)}' for service code {code}.");
            Assert.True(turkish.ContainsKey(ServiceText.KeyOf(code)), $"No Turkish resource '{ServiceText.KeyOf(code)}' for service code {code}.");
        });
    }

    [Fact]
    public void Every_warning_and_error_code_the_engine_records_is_a_service_message_code()
    {
        var engine = typeof(WarningCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Concat(typeof(ErrorCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToList();

        Assert.NotEmpty(engine);
        Assert.All(engine, code => Assert.Contains(code, ServiceMessageCodes.All));
    }

    [Fact]
    public void The_resource_check_catches_a_missing_or_empty_translation_and_a_placeholder_lost_in_one()
    {
        var english = new Dictionary<string, string>
        {
            ["Same"] = "Back up now",
            ["OnlyEnglish"] = "Restore",
            ["Empty"] = "Plans",
            ["Count"] = "{0:N0} files, {1} read",
        };
        var turkish = new Dictionary<string, string>
        {
            ["Same"] = "Şimdi yedekle",
            ["OnlyTurkish"] = "Geri yükle",
            ["Empty"] = " ",
            ["Count"] = "{0:N0} dosya",
        };

        Assert.Equal(
            [
                "OnlyEnglish: only in English",
                "OnlyTurkish: only in Turkish",
                "Empty: empty in Turkish",
                "Count: placeholders {0}, {1} in English but {0} in Turkish",
            ],
            ResourceChecks.Differences(english, turkish));
    }

    [Fact]
    public void The_resource_check_catches_a_path_whose_backslash_became_an_escape_and_a_line_break_English_does_not_have()
    {
        var english = new Dictionary<string, string>
        {
            ["Share"] = @"Destination folder, or a share such as \\nas\backups\pc",
            ["Excludes"] = "One pattern per line, such as **\\node_modules:\nfolders end with \\",
            ["Wrapped"] = "Back up now",
            ["Kept"] = @"A share such as \\nas\backups\pc.",
        };
        var turkish = new Dictionary<string, string>
        {
            ["Share"] = "Hedef klasör ya da \\\nas\\backups\\pc gibi bir paylaşım",
            ["Excludes"] = "Her satıra bir desen, örneğin **\\node_modules:\nklasörler \\ ile biter",
            ["Wrapped"] = "Şimdi\nyedekle",
            ["Kept"] = @"\\nas\backups\pc gibi bir paylaşım",
        };

        Assert.Equal(
            [
                "Share: 0 line breaks in English but 1 in Turkish",
                @"Share: paths and patterns \\nas\backups\pc in English but \, as\backups\pc in Turkish",
                "Wrapped: 0 line breaks in English but 1 in Turkish",
            ],
            ResourceChecks.Differences(english, turkish));
    }

    [Fact]
    public void The_accessibility_check_catches_an_unnamed_button_and_accepts_named_ones()
    {
        var resources = new Dictionary<string, string>
        {
            ["Save.Content"] = "Save",
            ["Search.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"] = "Search",
        };
        const string Xaml = """
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Button Command="{x:Bind Go}" />
              <Button x:Uid="Save" />
              <TextBox x:Uid="Search" />
              <Button AutomationProperties.Name="{x:Bind Name}" />
              <ToggleSwitch Header="{x:Bind Label}" />
              <Button><TextBlock Text="{x:Bind Caption}" /></Button>
            </StackPanel>
            """;

        Assert.Equal(["line 2: <Button>"], XamlChecks.UnnamedInteractiveControls(Xaml, resources));
    }

    [Fact]
    public void The_accessibility_check_wants_progress_indicators_named_and_icon_only_buttons_named_and_tooltipped()
    {
        var resources = new Dictionary<string, string>
        {
            ["Expand.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"] = "Expand",
            ["Expand.[using:Microsoft.UI.Xaml.Controls]ToolTipService.ToolTip"] = "Expand",
            ["Saving.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"] = "Saving",
        };
        const string Xaml = """
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <ProgressBar IsIndeterminate="True" />
              <ProgressRing x:Uid="Saving" />
              <ProgressBar AutomationProperties.Name="{x:Bind UsageText}" />
              <Button><FontIcon Glyph="&#xE70D;" /></Button>
              <Button x:Uid="Expand"><FontIcon Glyph="&#xE70D;" /></Button>
              <Button AutomationProperties.Name="{x:Bind Name}"><SymbolIcon Symbol="Delete" /></Button>
              <AppBarButton x:Uid="Expand" Icon="Delete" />
            </StackPanel>
            """;

        Assert.Equal(["line 2: <ProgressBar>", "line 5: <Button>"], XamlChecks.UnnamedInteractiveControls(Xaml, resources));
        Assert.Equal(["line 5: <Button>", "line 7: <Button>"], XamlChecks.IconOnlyButtonsWithoutToolTip(Xaml, resources));
    }

    [Fact]
    public void The_theme_check_catches_hard_coded_colours_and_static_brushes_and_accepts_theme_resources()
    {
        const string Xaml = """
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <TextBlock Foreground="Red" Text="{x:Bind A}" />
              <Border Background="#FF202020" BorderBrush="{StaticResource AccentBrush}" />
              <SolidColorBrush x:Key="Mine" Color="#123456" />
              <TextBlock Foreground="{ThemeResource TextFillColorSecondaryBrush}" Text="{x:Bind B}" />
              <Button Background="Transparent" Content="{x:Bind C}" />
            </StackPanel>
            """;

        Assert.Equal(
            [
                "line 2: <TextBlock>.Foreground = \"Red\"",
                "line 3: <Border>.Background = \"#FF202020\"",
                "line 3: <Border>.BorderBrush = \"{StaticResource AccentBrush}\"",
                "line 4: <SolidColorBrush>.Color = \"#123456\"",
            ],
            XamlChecks.HardCodedColours(Xaml));
    }

    [Fact]
    public void The_keyboard_check_catches_controls_taken_out_of_the_tab_order_tab_indexes_and_hidden_focus()
    {
        const string Xaml = """
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Button IsTabStop="False" Content="{x:Bind A}" />
              <TextBox TabIndex="3" Header="{x:Bind B}" />
              <Button UseSystemFocusVisuals="False" Content="{x:Bind C}" />
              <ToggleSwitch FocusVisualPrimaryThickness="0" Header="{x:Bind D}" />
              <ListView>
                <ListView.ItemTemplate>
                  <DataTemplate><CheckBox IsTabStop="False" Content="{x:Bind E}" /></DataTemplate>
                </ListView.ItemTemplate>
              </ListView>
            </StackPanel>
            """;

        Assert.Equal(
            [
                "line 2: <Button>.IsTabStop = \"False\"",
                "line 3: <TextBox>.TabIndex = \"3\"",
                "line 4: <Button>.UseSystemFocusVisuals = \"False\"",
                "line 5: <ToggleSwitch>.FocusVisualPrimaryThickness = \"0\"",
            ],
            XamlChecks.KeyboardAndFocusOffences(Xaml));
    }

    [Fact]
    public void The_live_region_check_wants_status_progress_and_error_text_announced()
    {
        const string Xaml = """
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <TextBlock Text="{x:Bind ViewModel.ProgressText, Mode=OneWay}" />
              <TextBlock Text="{x:Bind ViewModel.Tree.Error, Mode=OneWay}" />
              <TextBlock Text="{x:Bind ViewModel.Editor.NameError, Mode=OneWay, FallbackValue=''}" />
              <TextBlock Text="{x:Bind ViewModel.Summary, Mode=OneWay}" AutomationProperties.LiveSetting="Polite" />
              <StackPanel AutomationProperties.LiveSetting="Assertive"><TextBlock Text="{x:Bind ViewModel.StatusText, Mode=OneWay}" /></StackPanel>
              <TextBlock Text="{x:Bind Name}" />
              <TextBlock Text="{x:Bind Error}" />
            </StackPanel>
            """;

        Assert.Equal(["line 2: <TextBlock>", "line 3: <TextBlock>", "line 4: <TextBlock>"], XamlChecks.SilentStatusText(Xaml));
    }

    [Fact]
    public void The_colour_only_check_catches_state_shown_by_a_coloured_shape_or_icon_alone()
    {
        const string Xaml = """
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Grid><Ellipse Fill="{ThemeResource SystemFillColorCriticalBrush}" /></Grid>
              <Grid><FontIcon Glyph="&#xE783;" Foreground="{x:Bind StateBrush, Mode=OneWay}" /></Grid>
              <FontIcon Glyph="&#xE783;" Foreground="{ThemeResource SystemFillColorCautionBrush}" AutomationProperties.Name="{x:Bind Warning}" />
              <StackPanel><FontIcon Glyph="&#xE783;" Foreground="{ThemeResource SystemFillColorCriticalBrush}" /><TextBlock Text="{x:Bind Failed}" /></StackPanel>
              <TextBlock Foreground="{ThemeResource SystemFillColorCriticalBrush}" Text="{x:Bind Error}" />
              <Rectangle Fill="{ThemeResource CardBackgroundFillColorDefaultBrush}" />
            </StackPanel>
            """;

        Assert.Equal(["line 2: <Ellipse>", "line 3: <FontIcon>"], XamlChecks.ColourOnlyState(Xaml));
    }

    [Fact]
    public void The_XAML_literal_check_catches_literal_text_and_accepts_bindings_and_resources()
    {
        const string Xaml = """
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <TextBlock Text="Hello" />
              <TextBlock>Inline</TextBlock>
              <TextBlock Text="{x:Bind Greeting}" />
              <TextBlock x:Uid="Greeting" />
              <Button Content="" />
              <StackPanel.Resources>
                <Color x:Key="AppCardColor">#FFFFFFFF</Color>
                <x:String x:Key="Greeting">Hello</x:String>
              </StackPanel.Resources>
            </StackPanel>
            """;

        Assert.Equal(
            ["line 2: <TextBlock>.Text = \"Hello\"", "line 3: <TextBlock> contains text \"Inline\"", "line 9: <String> contains text \"Hello\""],
            XamlChecks.UserVisibleLiterals(Xaml));
        Assert.Equal(["line 5: <TextBlock> x:Uid=\"Greeting\""], XamlChecks.UidsWithoutResources(Xaml, new Dictionary<string, string>()));
    }

    [Fact]
    public void The_ViewModel_literal_check_catches_sentences_and_accepts_resource_keys_and_log_messages()
    {
        const string Source = """
            partial class Sample(IStrings strings)
            {
                [LoggerMessage(Message = "Service connection: {State}")]
                static partial void Log(ILogger logger, string state);

                string Title => "Back up now";
                string Status(int count) => $"{count} runs in progress";
                string Key => strings.Text("Settings_Title");
                string Formatted(int count) => strings.Format("Settings_RunsInProgress", count);
                string Dynamic(string state) => strings.Text($"Connection_{state}_Title");
                const string Separator = "&";
            }
            """;

        Assert.Equal(["line 6: \"Back up now\"", "line 7: \" runs in progress\""], ViewModelSourceChecks.UserVisibleLiterals(Source));
        Assert.Equal(["Settings_Title", "Settings_RunsInProgress"], ViewModelSourceChecks.ResourceKeys(Source));
    }

    /// <summary>The sizes Windows asks the app icon for, at 100% to 200% scaling and in the large views.</summary>
    private static readonly int[] AppIconSizes = [16, 20, 24, 32, 40, 48, 64, 256];

    /// <summary>One 16-byte icon directory entry for a square image of <paramref name="size"/> px.</summary>
    private static byte[] IconDirectoryEntry(int size, int length, int offset) =>
        [(byte)size, (byte)size, 0, 0, 1, 0, 32, 0, .. BitConverter.GetBytes(length), .. BitConverter.GetBytes(offset)];

    /// <summary>
    /// A theme whose Light dictionary passes the accent contrast check, followed by <paramref name="darkDictionary"/>
    /// (empty for none), so a test shows only the dictionary it is about.
    /// </summary>
    private static string ThemeWithPassingLight(string darkDictionary) => $"""
        <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <ResourceDictionary.ThemeDictionaries>
            <ResourceDictionary x:Key="Light">
              <SolidColorBrush x:Key="AppCanvasBrush" Color="#FFF8F9FA" />
              <SolidColorBrush x:Key="AppCardBrush" Color="#FFFFFFFF" />
              <SolidColorBrush x:Key="AppAccentBrush" Color="#FF4547C2" />
              <SolidColorBrush x:Key="AppTextOnAccentBrush" Color="#FFFFFFFF" />
            </ResourceDictionary>
            {darkDictionary}
          </ResourceDictionary.ThemeDictionaries>
        </ResourceDictionary>
        """;
}
