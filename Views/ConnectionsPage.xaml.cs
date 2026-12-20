using Microsoft.UI.Xaml;
using SingBoxWinUI.Services;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SingBoxWinUI.Helpers;
using SingBoxWinUI.ViewModels;

namespace SingBoxWinUI.Views;

public sealed partial class ConnectionsPage : Page
{
    /// <summary>WinUI 同时只允许一个 ContentDialog。</summary>
    private readonly DialogHost _dialogs = new();

    public ConnectionsViewModel ViewModel => App.Connections;

    /// <summary>本地化入口：界面上的 {x:Bind Loc.Xxx} 走这里。</summary>
    public LocalizationService Loc => LocalizationService.Instance;


    public ConnectionsPage()
    {
        NavigationCacheMode = NavigationCacheMode.Enabled;
        InitializeComponent();

        // 页面卸载时解绑单例事件，避免轻量模式回收页面时被静态事件钉住泄漏
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        ScheduleComboRefresh();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => ScheduleComboRefresh();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        // 只有页面可见时才轮询，切走就停
        ViewModel.IsActive = true;
        _ = ViewModel.RefreshNowAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.IsActive = false;
    }

    private async void OnCloseConnectionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ConnectionItem item })
        {
            await ViewModel.CloseConnectionAsync(item);
        }
    }

    private async void OnCloseAllClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = Loc.Say("断开全部连接", "Close All Connections"),
            Content = Loc.Say(
                $"将断开当前全部 {ViewModel.ConnectionCount} 条活动连接，确定继续？",
                $"This will close all {ViewModel.ConnectionCount} active connections. Continue?"),
            PrimaryButtonText = Loc.Say("全部断开", "Close All"),
            CloseButtonText = Loc.CommonCancel,
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        if (await _dialogs.ShowAsync(dialog) == ContentDialogResult.Primary)
        {
            await ViewModel.CloseAllAsync();
        }
    }

    private void ScheduleComboRefresh() => DispatcherQueue.TryEnqueue(
        Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
        () => ViewModel.RefreshComboSelections());
}
