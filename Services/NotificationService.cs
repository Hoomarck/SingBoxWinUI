using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace SingBoxWinUI.Services;

/// <summary>
/// 全局 Fluent Design 2 轻提示服务：统一管理全应用 6 个页面的临时通知。
/// 支持语义分级（Info / Success / Warning / Error）、自动消失倒计时、悬停暂停与手动关闭。
/// 持久性提示（如概览页 TUN 管理员权限条）不走本服务，仍由所在页面常驻展示。
/// </summary>
public sealed partial class NotificationService : ObservableObject
{
    private static readonly TimeSpan InfoDuration = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ProgressDuration = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan WarningDuration = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ErrorDuration = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan HoverResumeDuration = TimeSpan.FromSeconds(1.5);

    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;
    private int _epoch;
    private bool _isHovered;

    public NotificationService(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _timer = dispatcher.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Tick += OnTimerTick;
    }

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial InfoBarSeverity Severity { get; set; } = InfoBarSeverity.Informational;

    /// <summary>
    /// 展示一条自动消失、可手动关闭的轻提示（线程安全，可从任意线程调用）。
    /// 重复展示相同文案时同样会重新打开并重置倒计时。
    /// </summary>
    public void Show(string? message, InfoBarSeverity? severity = null, TimeSpan? duration = null)
    {
        if (!_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => Show(message, severity, duration));
            return;
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            Dismiss();
            return;
        }

        var trimmed = message.Trim();
        var resolvedSeverity = severity ?? InferSeverity(trimmed);
        var resolvedDuration = duration ?? ResolveDefaultDuration(trimmed, resolvedSeverity);

        _epoch++;
        _timer.Stop();

        Severity = resolvedSeverity;
        Message = trimmed;
        IsOpen = true;

        if (!_isHovered)
        {
            _timer.Interval = resolvedDuration;
            _timer.Start();
        }
    }

    /// <summary>指针悬停在通知条上时暂停自动消失，防止长文案读到一半消失。</summary>
    public void PauseAutoDismiss()
    {
        if (!_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(PauseAutoDismiss);
            return;
        }

        _isHovered = true;
        _timer.Stop();
    }

    /// <summary>指针离开通知条后延迟短暂时间再自动收起。</summary>
    public void ResumeAutoDismiss()
    {
        if (!_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(ResumeAutoDismiss);
            return;
        }

        _isHovered = false;
        if (!IsOpen)
        {
            return;
        }

        _timer.Stop();
        _timer.Interval = HoverResumeDuration;
        _timer.Start();
    }

    /// <summary>立即关闭当前通知并停止计时器。</summary>
    public void Dismiss()
    {
        if (!_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(Dismiss);
            return;
        }

        _epoch++;
        _isHovered = false;
        _timer.Stop();
        IsOpen = false;
        Message = string.Empty;
    }

    private void OnTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_isHovered)
        {
            return;
        }

        var captured = _epoch;
        if (captured != _epoch)
        {
            return;
        }

        _timer.Stop();
        IsOpen = false;
        Message = string.Empty;
    }

    /// <summary>根据文案语义自动匹配 Fluent InfoBar 级别（兼容简中 / 繁中 / 英文）。</summary>
    public static InfoBarSeverity InferSeverity(string message)
    {
        if (ContainsAny(message,
                "失败", "失敗", "错误", "錯誤", "无效", "無效", "异常", "異常",
                "Failed", "failed", "Error", "error", "Invalid", "Could not"))
        {
            return InfoBarSeverity.Error;
        }

        if (ContainsAny(message,
                "至少", "请先", "請先", "请填写", "請填寫", "不支持", "不支援",
                "未运行", "未執行", "未启用", "未啟用", "没有可", "沒有可",
                "已取消", "跳过", "略過", "尚未",
                "Please ", "At least", "not running", "is off", "cancelled", "No logs", "No remote", "does not support"))
        {
            return InfoBarSeverity.Warning;
        }

        if (IsProgressMessage(message))
        {
            return InfoBarSeverity.Informational;
        }

        if (ContainsAny(message,
                "已上传", "已上傳", "已导出", "已匯出", "已恢复", "已還原",
                "已复制", "已複製", "已更新", "已切换", "已切換", "已保存", "已儲存",
                "已删除", "已刪除", "已清空", "已清除", "已开启", "已開啟",
                "已关闭", "已關閉", "已导入", "已匯入", "已断开", "已中斷",
                "已启用", "已啟用", "已禁用", "已停用", "已按新", "已创建", "已建立",
                "已刷新", "已重整", "连接正常", "連線正常", "完成",
                "Uploaded", "Exported", "Restored", "Copied", "Updated", "updated",
                "Switched", "Saved", "saved", "Deleted", "cleared", "enabled", "disabled",
                "Imported", "Refreshed", "reachable", "restarted", "Closed", "Done:", "complete"))
        {
            return InfoBarSeverity.Success;
        }

        return InfoBarSeverity.Informational;
    }

    private static TimeSpan ResolveDefaultDuration(string message, InfoBarSeverity severity)
    {
        if (IsProgressMessage(message))
        {
            return ProgressDuration;
        }

        return severity switch
        {
            InfoBarSeverity.Error => ErrorDuration,
            InfoBarSeverity.Warning => WarningDuration,
            _ => InfoDuration,
        };
    }

    private static bool IsProgressMessage(string message) =>
        message.StartsWith("正在", StringComparison.Ordinal)
        || message.EndsWith('…')
        || message.EndsWith("...", StringComparison.Ordinal);

    private static bool ContainsAny(string text, params string[] keywords)
    {
        foreach (var keyword in keywords)
        {
            if (text.Contains(keyword, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
