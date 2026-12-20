using System.Collections.Specialized;
using System.IO;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SingBoxWinUI.Services;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SingBoxWinUI.Helpers;
using SingBoxWinUI.ViewModels;

namespace SingBoxWinUI.Views;

public sealed partial class LogsPage : Page
{
    /// <summary>页面是否在 Frame 中可见（缓存页切走后仍会收到集合变更，需据此跳过滚动）。</summary>
    private bool _isPageVisible;

    /// <summary>是否已排入一次低优先级滚动，用于把同一帧内的多次新增合并成一次。</summary>
    private bool _scrollPending;

    public LogsViewModel ViewModel => App.Logs;

    /// <summary>本地化入口：界面上的 {x:Bind Loc.Xxx} 走这里。</summary>
    public LocalizationService Loc => LocalizationService.Instance;


    public LogsPage()
    {
        NavigationCacheMode = NavigationCacheMode.Enabled;
        InitializeComponent();

        // 在 Loaded/Unloaded 配对挂摘全局事件，确保轻量模式淘汰页面后无强引用残留
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;

        ViewModel.FilteredLogs.CollectionChanged -= OnFilteredLogsChanged;
        ViewModel.FilteredLogs.CollectionChanged += OnFilteredLogsChanged;

        ScheduleComboRefresh();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        ViewModel.FilteredLogs.CollectionChanged -= OnFilteredLogsChanged;
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => ScheduleComboRefresh();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isPageVisible = true;

        // 进页面先贴到底部（AutoScroll 开启时）
        if (ViewModel.AutoScroll && ViewModel.FilteredLogs.Count > 0)
        {
            ScheduleScrollToEnd();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isPageVisible = false;
    }

    private void OnFilteredLogsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_isPageVisible
            || e.Action != NotifyCollectionChangedAction.Add
            || !ViewModel.AutoScroll)
        {
            return;
        }

        // 等布局跑完再滚，否则拿到的还是旧的 ScrollableHeight
        ScheduleScrollToEnd();
    }

    private void ScheduleScrollToEnd()
    {
        if (_scrollPending)
        {
            return;
        }

        _scrollPending = true;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ScrollToEnd))
        {
            _scrollPending = false;
        }
    }

    private void ScrollToEnd()
    {
        _scrollPending = false;

        if (!_isPageVisible || !ViewModel.AutoScroll || ViewModel.FilteredLogs.Count == 0)
        {
            return;
        }

        LogList.ScrollIntoView(ViewModel.FilteredLogs[^1]);
    }

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.FilteredLogs.Count == 0)
        {
            ViewModel.StatusText = Loc.Say("没有可导出的日志", "No logs to export");
            return;
        }

        var pick = await FilePickerHelper.PickSaveFileAsync(
            $"singbox-logs-{DateTime.Now:yyyyMMdd-HHmmss}.log",
            (Loc.Say("日志文件", "Log files"), ".log"),
            (Loc.Say("文本文件", "Text files"), ".txt"));

        if (pick.Path is null)
        {
            if (pick.Error is not null)
            {
                ViewModel.StatusText = pick.Error;
            }

            return;
        }

        try
        {
            await File.WriteAllTextAsync(pick.Path, ViewModel.BuildText());
            ViewModel.StatusText = Loc.Say(
                $"已导出 {ViewModel.FilteredLogs.Count} 条日志到 {pick.Name}",
                $"Exported {ViewModel.FilteredLogs.Count} entries to {pick.Name}");
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = Loc.Say($"导出失败：{ex.Message}", $"Export failed: {ex.Message}");
        }
    }

    private void ScheduleComboRefresh() => DispatcherQueue.TryEnqueue(
        Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
        () => ViewModel.RefreshComboSelections());
}
