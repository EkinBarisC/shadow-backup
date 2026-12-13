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
    public static Style DotStyleOf(HomePlanState state) => StyleNamed(PlanStateStyles(state).Dot);

    /// <summary>A plan row's state text, in the colour of its dot.</summary>
    public static Style TextStyleOf(HomePlanState state) => StyleNamed(PlanStateStyles(state).Text);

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

    /// <summary>The one map of a plan row's state to its dot's and its text's styles, so the two always agree.</summary>
    private static (string Dot, string Text) PlanStateStyles(HomePlanState state) => state switch
    {
        HomePlanState.Done => ("AppStatusDotOkStyle", "AppStatusOkTextStyle"),
        HomePlanState.Running => ("AppStatusDotStyle", "AppStatusTextStyle"),
        _ => ("AppStatusDotWaitingStyle", "AppStatusWaitingTextStyle"),
    };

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
