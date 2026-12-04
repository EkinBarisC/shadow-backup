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
        AssertNone(file => XamlChecks.HardCodedColours(File.ReadAllText(file)), "Colours not from a {ThemeResource} (high contrast and dark theme need theme brushes)");
    }

    [Fact]
    public void Every_control_in_the_app_is_in_the_tab_order_with_visible_focus()
    {
        AssertNone(file => XamlChecks.KeyboardAndFocusOffences(File.ReadAllText(file)), "Keyboard order or focus visuals overridden");
    }

    [Fact]
    public void Status_progress_and_error_text_in_the_app_is_a_live_region()
    {
        AssertNone(file => XamlChecks.SilentStatusText(File.ReadAllText(file)), "Status, progress or error text Narrator does not announce (set AutomationProperties.LiveSetting)");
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
            </StackPanel>
            """;

        Assert.Equal(["line 2: <TextBlock>.Text = \"Hello\"", "line 3: <TextBlock> contains text \"Inline\""], XamlChecks.UserVisibleLiterals(Xaml));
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
}
