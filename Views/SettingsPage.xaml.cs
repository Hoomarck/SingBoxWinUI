using System.IO;
using Microsoft.UI.Xaml;
using SingBoxWinUI.Services;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SingBoxWinUI.Helpers;
using SingBoxWinUI.ViewModels;

namespace SingBoxWinUI.Views;

public sealed partial class SettingsPage : Page
{
    /// <summary>复用的设置页 ViewModel：轻量模式释放 XAML 视觉树后重建页面时，不重复探测内核/更新。</summary>
    private static SettingsViewModel? _sharedViewModel;

    public SettingsViewModel ViewModel { get; }

    public RuleSetsViewModel RuleSets => App.RuleSets;

    private readonly DialogHost _dialogs = new();

    /// <summary>本地化入口：界面上的 {x:Bind Loc.Xxx} 走这里。</summary>
    public LocalizationService Loc => LocalizationService.Instance;


    public SettingsPage()
    {
        // Enabled：日常切页命中缓存不重建；进轻量模式清空 CacheSize 时允许真正释放 XAML 视觉树
        NavigationCacheMode = NavigationCacheMode.Enabled;

        ViewModel = _sharedViewModel ??= new SettingsViewModel(App.AppSettings);

        InitializeComponent();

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

    // ---- sing-box 内核更新 ----

    private async void OnUpdateKernelClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = Loc.KernelUpdateConfirmTitle,
            Content = Loc.KernelUpdateConfirm,
            PrimaryButtonText = Loc.CommonOk,
            CloseButtonText = Loc.CommonCancel,
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        if (await _dialogs.ShowAsync(dialog) == ContentDialogResult.Primary)
        {
            await ViewModel.UpdateKernelCommand.ExecuteAsync(null);
        }
    }

    // ---- 备份与恢复 ----

    private async void OnExportBackupClick(object sender, RoutedEventArgs e)
    {
        var pick = await FilePickerHelper.PickSaveFileAsync(
            $"singbox-backup-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            (LocalizationService.Instance.SetBackupFileType, ".zip"));

        if (pick.Path is null)
        {
            if (pick.Error is not null)
            {
                ViewModel.StatusMessage = pick.Error;
            }

            return;
        }

        try
        {
            App.AppSettings.Flush();
            var data = App.Backup.CreateBackup();
            await File.WriteAllBytesAsync(pick.Path, data);
            ViewModel.StatusMessage = Loc.Say(
                $"已导出备份 {pick.Name}（{data.Length / 1024} KB）",
                $"Backup exported to {pick.Name} ({data.Length / 1024} KB)");
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = Loc.Say($"导出失败：{ex.Message}", $"Export failed: {ex.Message}");
        }
    }

    private async void OnRestoreLocalClick(object sender, RoutedEventArgs e)
    {
        var pick = await FilePickerHelper.PickOpenFileAsync(".zip");
        if (pick.Path is null)
        {
            if (pick.Error is not null)
            {
                ViewModel.StatusMessage = pick.Error;
            }

            return;
        }

        if (!await ConfirmRestoreAsync(LocalizationService.Instance.SetRestoreLocal))
        {
            return;
        }

        try
        {
            await using var stream = File.OpenRead(pick.Path);
            var count = App.Backup.Restore(stream);
            await App.ReloadAfterRestoreAsync();
            ViewModel.ReloadFromSettings();
            ViewModel.StatusMessage = Loc.Say(
                $"已从 {pick.Name} 恢复 {count} 个文件",
                $"Restored {count} files from {pick.Name}");
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = Loc.Say($"恢复失败：{ex.Message}", $"Restore failed: {ex.Message}");
        }
    }

    private async void OnTestWebDavClick(object sender, RoutedEventArgs e)
    {
        try
        {
            App.AppSettings.Flush();
            ViewModel.StatusMessage = Loc.Say("正在测试 WebDAV 连接…", "Testing WebDAV connection...");
            var result = await App.Backup.WebDavTestConnectionAsync(App.AppSettings.Current);

            if (result.RemoteBackup.Exists)
            {
                var updatedText = result.RemoteBackup.LastModified is { } lm
                    ? lm.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                    : null;

                ViewModel.StatusMessage = updatedText is not null
                    ? Loc.Say(
                        $"WebDAV 连接正常，云端已有备份（更新于 {updatedText}）",
                        $"WebDAV reachable; remote backup exists (updated {updatedText})")
                    : Loc.Say(
                        "WebDAV 连接正常，云端已有备份",
                        "WebDAV reachable; remote backup exists");
            }
            else if (result.DirectoryCreated)
            {
                ViewModel.StatusMessage = Loc.Say(
                    "WebDAV 连接正常（已自动创建目录），云端暂无备份",
                    "WebDAV reachable (directory created); no remote backup yet");
            }
            else
            {
                ViewModel.StatusMessage = Loc.Say(
                    "WebDAV 连接正常，云端暂无备份",
                    "WebDAV reachable; no remote backup yet");
            }
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = Loc.Say($"WebDAV 连接失败：{ex.Message}", $"WebDAV connection failed: {ex.Message}");
        }
    }

    private async void OnWebDavBackupClick(object sender, RoutedEventArgs e)
    {
        try
        {
            App.AppSettings.Flush();
            ViewModel.StatusMessage = Loc.Say("正在检查云端备份状态…", "Checking remote backup status...");
            var check = await App.Backup.CheckRemoteConflictAsync(App.AppSettings.Current);

            if (check.HasConflict)
            {
                if (!await ConfirmWebDavOverwriteAsync(check))
                {
                    ViewModel.StatusMessage = Loc.Say("已取消上传，云端备份保持不变", "Upload cancelled; remote backup unchanged");
                    return;
                }
            }

            ViewModel.StatusMessage = Loc.Say("正在上传 WebDAV 备份…", "Uploading WebDAV backup...");
            var data = App.Backup.CreateBackup(revision: check.SuggestedNextRevision);
            var target = await App.Backup.WebDavBackupAsync(App.AppSettings.Current, data);
            ViewModel.StatusMessage = Loc.Say(
                $"已上传 {data.Length / 1024} KB 到 {target}（rev {check.SuggestedNextRevision}）",
                $"Uploaded {data.Length / 1024} KB to {target} (rev {check.SuggestedNextRevision})");
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = Loc.Say($"WebDAV 备份失败：{ex.Message}", $"WebDAV backup failed: {ex.Message}");
        }
    }

    private async void OnRestoreWebDavClick(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmRestoreAsync(LocalizationService.Instance.SetRestoreWebDav))
        {
            return;
        }

        try
        {
            App.AppSettings.Flush();
            ViewModel.StatusMessage = LocalizationService.Instance.Say("正在下载云端备份…", "Downloading cloud backup...");
            var download = await App.Backup.WebDavDownloadWithMetadataAsync(App.AppSettings.Current);

            using var stream = new MemoryStream(download.Payload, writable: false);
            var count = App.Backup.Restore(stream);
            App.Backup.RecordSyncedState(download.Etag, download.Manifest, overrideSharedHash: App.Backup.ComputeSharedHash());

            await App.ReloadAfterRestoreAsync();
            ViewModel.ReloadFromSettings();
            ViewModel.StatusMessage = Loc.Say(
                $"已从 WebDAV 恢复 {count} 个文件",
                $"Restored {count} files from WebDAV");
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = Loc.Say($"WebDAV 恢复失败：{ex.Message}", $"WebDAV restore failed: {ex.Message}");
        }
    }

    private async Task<bool> ConfirmWebDavOverwriteAsync(WebDavConflictCheckResult check)
    {
        var metaZh = BuildRemoteMetaText(check, english: false);
        var metaEn = BuildRemoteMetaText(check, english: true);

        var content = Loc.Say(
            $"云端备份可能来自其他设备（如手机端）{metaZh}，确定用本机配置覆盖云端吗？",
            $"The remote backup may come from another device (such as mobile){metaEn}. Overwrite it with your local configuration?");

        var dialog = new ContentDialog
        {
            Title = Loc.Say("确认覆盖云端备份", "Overwrite Remote Backup?"),
            Content = content,
            PrimaryButtonText = Loc.Say("覆盖上传", "Overwrite"),
            CloseButtonText = Loc.CommonCancel,
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        return await _dialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private static string BuildRemoteMetaText(WebDavConflictCheckResult check, bool english)
    {
        var details = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(check.RemoteSourceDevice))
        {
            details.Add(english
                ? $"source: {check.RemoteSourceDevice}"
                : $"来源：{check.RemoteSourceDevice}");
        }

        if (!string.IsNullOrWhiteSpace(check.RemoteUpdatedAt)
            && DateTimeOffset.TryParse(
                check.RemoteUpdatedAt,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            var text = parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            details.Add(english ? $"updated: {text}" : $"时间：{text}");
        }
        else if (check.RemoteLastModified is { } lm)
        {
            var text = lm.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            details.Add(english ? $"updated: {text}" : $"时间：{text}");
        }

        if (details.Count == 0)
        {
            return string.Empty;
        }

        return english
            ? $" ({string.Join(", ", details)})"
            : $"（{string.Join("，", details)}）";
    }

    private void OnWebDavPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox box)
        {
            ViewModel.WebDavPassword = box.Password;
        }
    }

    private async Task<bool> ConfirmRestoreAsync(string title)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = LocalizationService.Instance.SetRestoreConfirm,
            PrimaryButtonText = LocalizationService.Instance.SetRestoreConfirmButton,
            CloseButtonText = LocalizationService.Instance.CommonCancel,
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        return await _dialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private void OnStatusInfoBarClosed(InfoBar sender, object args)
    {
        ViewModel.StatusMessage = string.Empty;
    }

    private void ScheduleComboRefresh() => DispatcherQueue.TryEnqueue(
        Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
        () => ViewModel.RefreshComboSelections());
}
