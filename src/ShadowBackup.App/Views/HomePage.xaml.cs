using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App.Views;

public sealed partial class HomePage : Page
{
    private ShellViewModel? _shell;

    public HomePage()
    {
        ViewModel = App.Services.GetRequiredService<HomeViewModel>();
        InitializeComponent();
    }

    public HomeViewModel ViewModel { get; }

    /// <summary>Shown unless <paramref name="value"/> holds.</summary>
    public static Visibility VisibleUnless(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>The negation of <paramref name="value"/>.</summary>
    public static bool Not(bool value) => !value;

    /// <summary>A failed backup or a stopped service is an error bar; a forgotten key or a nearly full destination is a warning.</summary>
    public static InfoBarSeverity SeverityOf(AttentionKind kind) =>
        kind is AttentionKind.FailedRun or AttentionKind.ServiceNotRunning ? InfoBarSeverity.Error : InfoBarSeverity.Warning;

    /// <summary>The overall status's dot, which repeats what its sentence says.</summary>
    public static Style DotStyleOf(ProtectionStatus status) => StyleNamed(status switch
    {
        ProtectionStatus.Protected => "AppStatusDotOkStyle",
        ProtectionStatus.NeedsAttention => "AppStatusDotWaitingStyle",
        _ => "AppStatusDotErrorStyle",
    });

    /// <summary>A plan row's dot: done (success), running (accent) or waiting (warning).</summary>
    public static Style DotStyleOf(HomePlanState state) => StyleNamed(state switch
    {
        HomePlanState.Done => "AppStatusDotOkStyle",
        HomePlanState.Running => "AppStatusDotStyle",
        _ => "AppStatusDotWaitingStyle",
    });

    /// <summary>A plan row's state text, in the colour of its dot.</summary>
    public static Style TextStyleOf(HomePlanState state) => StyleNamed(state switch
    {
        HomePlanState.Done => "AppStatusOkTextStyle",
        HomePlanState.Running => "AppStatusTextStyle",
        _ => "AppStatusWaitingTextStyle",
    });

    /// <summary>The timeline's share before the last-backup mark.</summary>
    public static GridLength Before(double position) => new(Math.Max(position, 0.0001), GridUnitType.Star);

    /// <summary>The timeline's share after the last-backup mark.</summary>
    public static GridLength After(double position) => new(Math.Max(1 - position, 0.0001), GridUnitType.Star);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _shell = e?.Parameter as ShellViewModel;
    }

    private static Style StyleNamed(string key) => (Style)Application.Current.Resources[key];

    private void OnAttentionClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (sender.DataContext is AttentionItem item)
        {
            ViewModel.DismissAttention(item);
        }
    }

    private void OnAttentionAction(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is AttentionItem item)
        {
            Show(item.ActionPage);
        }
    }

    private void OnActivity(object sender, RoutedEventArgs e) => Show(PageKind.Activity);

    private void OnEditPlan(object sender, RoutedEventArgs e) => Show(PageKind.Plans);

    private void Show(PageKind page)
    {
        if (_shell is not null)
        {
            _shell.CurrentPage = page;
        }
    }
}
