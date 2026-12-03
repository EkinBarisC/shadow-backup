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
    public void Every_warning_code_the_engine_records_is_a_service_message_code()
    {
        var engine = typeof(WarningCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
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
