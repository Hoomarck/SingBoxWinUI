using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace SingBoxWinUI.Services;

/// <summary>
/// 纯 Win32 托盘图标：Shell_NotifyIcon + 消息窗口 + 原生右键菜单。
/// 不引入任何第三方包；所有调用都必须在 UI 线程（有消息泵）上执行。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const int WmApp = 0x8000;
    private const int WmTrayIcon = WmApp + 1;
    private const int WmNull = 0x0000;
    private const int WmDestroy = 0x0002;
    private const uint WmQueryEndSession = 0x0011;
    private const uint WmEndSession = 0x0016;
    private const uint WmDisplayChange = 0x007E;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const uint WmPowerBroadcast = 0x0218;

    // WM_POWERBROADCAST 的 wParam：从睡眠/休眠恢复的时刻。只用来触发托盘图标自检，不触发内核重启。
    private const int PbtApmResumeSuspend = 0x0007;
    private const int PbtApmResumeAutomatic = 0x0012;

    private const uint NimAdd = 0;
    private const uint NimModify = 1;
    private const uint NimDelete = 2;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint MfGrayed = 0x00000001;
    private const uint MfChecked = 0x00000008;
    private const uint MfPopup = 0x00000010;

    private const uint TpmLeftAlign = 0x0000;
    private const uint TpmTopAlign = 0x0000;
    private const uint TpmReturnCmd = 0x0100;

    private const int IdiApplication = 32512;
    private const uint MsgfltAllow = 1;

    /// <summary>任务栏重建广播。消息窗口（HWND_MESSAGE）收不到 HWND_BROADCAST，必须用顶层窗口。</summary>
    private static readonly uint TaskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

    /// <summary>托盘图标后台低频自愈间隔（30–60 秒区间）。</summary>
    private static readonly TimeSpan WatchdogInterval = TimeSpan.FromSeconds(45);

    /// <summary>电源恢复后延迟多久做一次托盘自检：给任务栏留出恢复时间，同时合并同一次唤醒的重复广播。</summary>
    private static readonly TimeSpan ResumeEnsureDelay = TimeSpan.FromMilliseconds(2500);

    private readonly string _tooltip;
    private readonly Func<bool> _isCoreRunning;
    private readonly Action _showWindow;
    private readonly Action _toggleCore;
    private readonly Action _exitApp;
    private readonly Func<bool> _isSystemProxyChecked;
    private readonly Action _toggleSystemProxy;
    private readonly Func<string> _getClashMode;
    private readonly Action<string> _setClashMode;

    // 委托必须被字段持有，否则 GC 后窗口过程指针失效会直接崩
    private readonly WndProcDelegate _wndProcDelegate;

    /// <summary>UI 线程队列：开机重试循环必须回到有消息泵的线程上补注册。</summary>
    private readonly DispatcherQueue? _dispatcher;

    /// <summary>最近一次成功注册的 NOTIFYICONDATA，NIM_MODIFY / 重建时复用。</summary>
    private NotifyIconData _nid;

    private int _retryRunning;

    /// <summary>周期低频自愈计时器（UI 线程回调）：只做托盘图标探活与重建，绝不碰内核。</summary>
    private DispatcherQueueTimer? _watchdogTimer;

    /// <summary>电源恢复后的单次托盘自检计时器（UI 线程回调）；重复广播时重启计时做防抖合并。</summary>
    private DispatcherQueueTimer? _resumeEnsureTimer;

    private IntPtr _hwnd;
    private IntPtr _icon;
    private IntPtr _instance;
    private string? _className;
    private bool _iconIsShared;
    private volatile bool _isVisible;
    private volatile bool _disposed;

    public TrayIconService(
        string tooltip,
        Func<bool> isCoreRunning,
        Action showWindow,
        Action toggleCore,
        Action exitApp,
        Func<bool> isSystemProxyChecked,
        Action toggleSystemProxy,
        Func<string> getClashMode,
        Action<string> setClashMode)
    {
        _tooltip = tooltip;
        _isCoreRunning = isCoreRunning;
        _showWindow = showWindow;
        _toggleCore = toggleCore;
        _exitApp = exitApp;
        _isSystemProxyChecked = isSystemProxyChecked;
        _toggleSystemProxy = toggleSystemProxy;
        _getClashMode = getClashMode;
        _setClashMode = setClashMode;
        _wndProcDelegate = WndProc;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
    }

    /// <summary>托盘图标当前是否已登记。支持字段为 volatile：重试循环在后台线程读取。</summary>
    public bool IsVisible
    {
        get => _isVisible;
        private set => _isVisible = value;
    }

    /// <summary>创建隐藏消息窗口并添加托盘图标。返回是否成功。</summary>
    public bool Show()
    {
        if (IsVisible)
        {
            return true;
        }

        try
        {
            var instance = GetModuleHandle(null);

            // 类名固定，第二个实例要靠它 FindWindowEx 找到这个隐藏窗口
            var className = SingleInstance.TrayWindowClass;

            var windowClass = new WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = instance,
                lpszClassName = className,
            };

            if (RegisterClassExW(ref windowClass) == 0)
            {
                return false;
            }

            // hWndParent 必须是 0：HWND_MESSAGE 窗口收不到 HWND_BROADCAST 的 "TaskbarCreated"，
            // 开机自启早于 explorer.exe 就绪时图标就永久丢失。窗口 style=0（无 WS_VISIBLE）不会出现在任务栏。
            _hwnd = CreateWindowExW(0, className, "SingBoxWinUI.Tray", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                // 窗口没建出来必须把刚注册的窗口类反注册掉，
                // 否则下次 Show 会因 ERROR_CLASS_ALREADY_EXISTS 永久失败（窗口类泄漏）。
                UnregisterClassW(className, instance);
                return false;
            }

            // 记下类名与模块句柄，Dispose 时要反注册（否则再次 Show 会类名冲突）
            _className = className;
            _instance = instance;

            // 显式放行两条跨权限消息：唤醒（低权限实例 → 本进程）与任务栏重建（explorer → 本进程）
            if (SingleInstance.WakeUpMessage != 0)
            {
                ChangeWindowMessageFilterEx(_hwnd, SingleInstance.WakeUpMessage, MsgfltAllow, IntPtr.Zero);
            }

            if (TaskbarCreatedMessage != 0)
            {
                ChangeWindowMessageFilterEx(_hwnd, TaskbarCreatedMessage, MsgfltAllow, IntPtr.Zero);
            }

            // 隐藏窗口已就绪：启动周期低频自愈（每 45 秒一次 NIM_MODIFY 探活，失效时重建图标）。
            StartWatchdog();

            _icon = LoadTrayIcon();

            var trayReady = FindWindowW("Shell_TrayWnd", null) != IntPtr.Zero;
            var registered = trayReady && RegisterIcon(deleteFirst: false);

            // 开机自启时 explorer 任务栏可能还没起来：后台每 1s 补注册，最多 60 次
            if (!registered)
            {
                StartRetryLoop();
            }

            return IsVisible;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private IntPtr LoadTrayIcon()
    {
        var icon = LoadAppIcon(out var shared);
        _iconIsShared = shared;
        return icon;
    }

    private IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        // 仅旁路记录系统电源广播，原有消息处理与返回值不变。
        if (message == WmPowerBroadcast)
        {
            RuntimeEventLog.SystemPowerBroadcast(wParam.ToInt64());

            // 睡眠/休眠恢复后任务栏可能没把旧图标重新挂上：延迟 2.5 秒在 UI 线程做一次托盘自检。
            // 这里只调度单次计时器、不阻塞 WndProc；只自愈托盘图标，绝不触发内核重启。
            var powerEvent = unchecked((int)wParam.ToInt64());
            if (powerEvent is PbtApmResumeSuspend or PbtApmResumeAutomatic)
            {
                ScheduleResumeEnsure();
            }
        }
        else if (message == WmDisplayChange)
        {
            var packed = lParam.ToInt64();
            var width = (int)(packed & 0xFFFF);
            var height = (int)((packed >> 16) & 0xFFFF);
            RuntimeEventLog.DisplayChanged(width, height);
        }
        else if (message == WmQueryEndSession)
        {
            RuntimeEventLog.TrayWindowEvent("query_end_session", lParam.ToInt64());
        }
        else if (message == WmEndSession)
        {
            RuntimeEventLog.TrayWindowEvent("end_session", wParam.ToInt64());
        }
        else if (message == WmDestroy)
        {
            RuntimeEventLog.TrayWindowEvent("destroy", _disposed ? 1 : 0);
        }

        // 第二个实例发来的唤醒消息（可能是低权限进程，靠 ChangeWindowMessageFilterEx 放行）
        if (message == SingleInstance.WakeUpMessage && message != 0)
        {
            _showWindow();
            return IntPtr.Zero;
        }

        // explorer 重启 / 任务栏重建：托盘图标会全部失效，必须删掉再重新加
        if (TaskbarCreatedMessage != 0 && message == TaskbarCreatedMessage)
        {
            RegisterIcon(deleteFirst: true);
            return IntPtr.Zero;
        }

        if (message == WmTrayIcon)
        {
            var mouseMessage = (uint)(lParam.ToInt64() & 0xFFFF);

            if (mouseMessage == WmLButtonDblClk)
            {
                _showWindow();
            }
            else if (mouseMessage == WmRButtonUp || mouseMessage == WmContextMenu)
            {
                ShowContextMenu();
            }

            return IntPtr.Zero;
        }

        // 不能在这里 PostQuitMessage，否则会把整个应用的消息泵关掉
        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    /// <summary>构造一份完整的 NOTIFYICONDATA。</summary>
    private NotifyIconData BuildNotifyIconData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = NifMessage | NifIcon | NifTip,
        uCallbackMessage = WmTrayIcon,
        hIcon = _icon,
        szTip = _tooltip,
    };

    /// <summary>
    /// 注册/重建图标。deleteFirst=true 时先 NIM_DELETE 再 NIM_ADD，
    /// 避免任务栏重建或首次半失败后残留一条无法响应的旧图标。
    /// </summary>
    private bool RegisterIcon(bool deleteFirst)
    {
        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            if (deleteFirst)
            {
                var remove = new NotifyIconData
                {
                    cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
                    hWnd = _hwnd,
                    uID = 1,
                };
                Shell_NotifyIconW(NimDelete, ref remove);
                IsVisible = false;
            }

            var data = BuildNotifyIconData();
            if (!Shell_NotifyIconW(NimAdd, ref data))
            {
                RuntimeEventLog.TrayRegisterResult(false, deleteFirst, Marshal.GetLastWin32Error());
                return false;
            }

            _nid = data;
            IsVisible = true;
            RuntimeEventLog.TrayRegisterResult(true, deleteFirst, 0);
            return true;
        }
        catch (Exception ex)
        {
            RuntimeEventLog.TrayRegisterResult(false, deleteFirst, ex.HResult);
            return false;
        }
    }

    /// <summary>
    /// 隐藏到托盘 / 唤醒窗口时的自愈保底：先用 NIM_MODIFY 探测图标是否还活着，
    /// 失败说明任务栏重建过或图标被系统清掉，立刻删掉重加。
    /// </summary>
    public bool EnsureTrayIcon()
    {
        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var probe = _nid.cbSize == 0 ? BuildNotifyIconData() : _nid;
            if (Shell_NotifyIconW(NimModify, ref probe))
            {
                IsVisible = true;
                return true;
            }

            RuntimeEventLog.TrayProbeFailed(Marshal.GetLastWin32Error());
            return RegisterIcon(deleteFirst: true);
        }
        catch (Exception ex)
        {
            RuntimeEventLog.TrayProbeFailed(ex.HResult);
            return false;
        }
    }

    /// <summary>
    /// 由 Show 在隐藏窗口创建成功后调用一次：启动周期低频自愈计时器。
    /// 回调在 UI 线程执行，复用 EnsureTrayIcon 的 NIM_MODIFY 探活与失败重建，不触碰内核。
    /// </summary>
    private void StartWatchdog()
    {
        if (_dispatcher is null || _watchdogTimer is not null || _disposed)
        {
            return;
        }

        try
        {
            var timer = _dispatcher.CreateTimer();
            timer.Interval = WatchdogInterval;
            timer.IsRepeating = true;
            timer.Tick += OnWatchdogTick;
            _watchdogTimer = timer;
            timer.Start();
        }
        catch (Exception)
        {
            // 自愈只是保底：计时器创建失败不影响托盘注册与主流程
        }
    }

    private void OnWatchdogTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return;
        }

        // 开机补注册循环还在跑时让位给它，避免两条路径交替改写 _nid
        if (Volatile.Read(ref _retryRunning) != 0)
        {
            return;
        }

        EnsureTrayIcon();
    }

    /// <summary>
    /// 电源恢复广播的防抖调度：同一次唤醒常连发多条恢复广播，重复触发时重启同一个单次计时器，
    /// 2.5 秒内没有新广播才在 UI 线程执行一次 EnsureTrayIcon。只调度计时器，不阻塞 WndProc。
    /// </summary>
    private void ScheduleResumeEnsure()
    {
        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var timer = _resumeEnsureTimer;
            if (timer is null)
            {
                var dispatcher = _dispatcher ?? DispatcherQueue.GetForCurrentThread();
                if (dispatcher is null)
                {
                    return;
                }

                timer = dispatcher.CreateTimer();
                timer.Interval = ResumeEnsureDelay;
                timer.IsRepeating = false;
                timer.Tick += OnResumeEnsureTick;
                _resumeEnsureTimer = timer;
            }
            else
            {
                // 先停再启，把倒计时重新拉回 2.5 秒
                timer.Stop();
            }

            timer.Start();
        }
        catch (Exception)
        {
            // 调度失败只影响这一次电源恢复自检，不影响电源广播原有返回路径
        }
    }

    private void OnResumeEnsureTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return;
        }

        // 单次计时器，仅做托盘图标探活与重建；不触发任何内核操作
        EnsureTrayIcon();
    }

    /// <summary>开机启动期后台重试：1s 一次、最多 60 次，全部在 UI 线程执行。</summary>
    private void StartRetryLoop()
    {
        if (_dispatcher is null || Interlocked.Exchange(ref _retryRunning, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                for (var attempt = 0; attempt < 60 && !_disposed && !IsVisible; attempt++)
                {
                    await Task.Delay(1000).ConfigureAwait(false);
                    if (_disposed || IsVisible)
                    {
                        break;
                    }

                    var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!_dispatcher.TryEnqueue(() =>
                    {
                        try
                        {
                            tcs.TrySetResult(
                                FindWindowW("Shell_TrayWnd", null) != IntPtr.Zero
                                && RegisterIcon(deleteFirst: true));
                        }
                        catch (Exception ex)
                        {
                            tcs.TrySetException(ex);
                        }
                    }))
                    {
                        break;
                    }

                    try
                    {
                        if (await tcs.Task.ConfigureAwait(false))
                        {
                            break;
                        }
                    }
                    catch (Exception)
                    {
                        // 单次失败继续重试
                    }
                }
            }
            catch (Exception)
            {
                // 重试循环不向启动流程抛
            }
            finally
            {
                Interlocked.Exchange(ref _retryRunning, 0);
            }
        });
    }

    private void ShowContextMenu()
    {
        var running = _isCoreRunning();
        var loc = LocalizationService.Instance;
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            AppendMenuW(menu, MfString, 1, loc.TrayShowWindow);
            AppendMenuW(menu, MfSeparator, 0, null);

            // 系统代理：勾选标记反映"当前是否真的生效"
            AppendMenuW(
                menu,
                MfString | (_isSystemProxyChecked() ? MfChecked : 0),
                10,
                loc.HomeSystemProxy);

            // 代理模式子菜单（互斥勾选）
            var modeMenu = CreatePopupMenu();
            if (modeMenu != IntPtr.Zero)
            {
                var currentMode = _getClashMode();
                // 菜单是每次右键现建的，直接按当前语言取文案即可，不需要额外刷新机制
                AppendMenuW(modeMenu, MfString | (IsMode(currentMode, "Rule") ? MfChecked : 0), 21, loc.TrayModeRule);
                AppendMenuW(modeMenu, MfString | (IsMode(currentMode, "Global") ? MfChecked : 0), 22, loc.TrayModeGlobal);
                AppendMenuW(modeMenu, MfString | (IsMode(currentMode, "Direct") ? MfChecked : 0), 23, loc.TrayModeDirect);

                AppendMenuW(menu, MfPopup, modeMenu, loc.HomeProxyMode);
            }

            AppendMenuW(menu, MfSeparator, 0, null);
            AppendMenuW(menu, MfString, 2, running ? loc.TrayStopCore : loc.TrayStartCore);
            AppendMenuW(menu, MfSeparator, 0, null);
            AppendMenuW(menu, MfString, 3, loc.TrayExit);

            GetCursorPos(out var point);

            // 必须先抢前台，否则菜单点外面不会消失
            SetForegroundWindow(_hwnd);

            var command = TrackPopupMenu(
                menu,
                TpmReturnCmd | TpmLeftAlign | TpmTopAlign,
                point.X,
                point.Y,
                0,
                _hwnd,
                IntPtr.Zero);

            PostMessageW(_hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);

            switch (command)
            {
                case 1:
                    _showWindow();
                    break;
                case 2:
                    _toggleCore();
                    break;
                case 3:
                    _exitApp();
                    break;
                case 10:
                    _toggleSystemProxy();
                    break;
                case 21:
                    _setClashMode("Rule");
                    break;
                case 22:
                    _setClashMode("Global");
                    break;
                case 23:
                    _setClashMode("Direct");
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static bool IsMode(string current, string expected) =>
        string.Equals(current, expected, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopTimers();

        try
        {
            if (IsVisible)
            {
                var data = new NotifyIconData
                {
                    cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
                    hWnd = _hwnd,
                    uID = 1,
                };

                Shell_NotifyIconW(NimDelete, ref data);
                IsVisible = false;
            }

            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }

            // 类不反注册的话，Dispose 之后再 Show() 会因 ERROR_CLASS_ALREADY_EXISTS 直接失败
            if (_className is not null && _instance != IntPtr.Zero)
            {
                UnregisterClassW(_className, _instance);
                _className = null;
            }

            if (_icon != IntPtr.Zero)
            {
                // 系统共享图标（LR_SHARED）不归我们释放，销毁它属于误用
                if (!_iconIsShared)
                {
                    DestroyIcon(_icon);
                }

                _icon = IntPtr.Zero;
            }
        }
        catch (Exception)
        {
            // 退出路径上不再抛
        }
    }

    /// <summary>停止并解绑自愈计时器；两项各自吞异常，保证退出路径不抛。</summary>
    private void StopTimers()
    {
        try
        {
            var watchdog = _watchdogTimer;
            _watchdogTimer = null;
            if (watchdog is not null)
            {
                watchdog.Stop();
                watchdog.Tick -= OnWatchdogTick;
            }
        }
        catch (Exception)
        {
            // 退出路径上不再抛
        }

        try
        {
            var resume = _resumeEnsureTimer;
            _resumeEnsureTimer = null;
            if (resume is not null)
            {
                resume.Stop();
                resume.Tick -= OnResumeEnsureTick;
            }
        }
        catch (Exception)
        {
            // 退出路径上不再抛
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public uint dwState;
        public uint dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        public uint uVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string file, int iconIndex, out IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WndClassEx windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowW(string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string className, IntPtr instance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint message, uint action, IntPtr changeInfo);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr instance, IntPtr iconName);

    /// <summary>
    /// 取 exe 里嵌入的应用图标（csproj 的 ApplicationIcon）。
    /// 托盘用 16x16，所以优先取 ExtractIconEx 的 small；取不到再退回系统默认图标。
    /// shared 表示拿到的是系统共享图标（LoadIcon 的 LR_SHARED），这种句柄不能 DestroyIcon。
    /// </summary>
    private static IntPtr LoadAppIcon(out bool shared)
    {
        shared = false;

        try
        {
            // 计划任务 ONLOGON 的默认 CWD 是 System32，所有路径都必须用绝对路径
            var candidates = new[]
            {
                Environment.ProcessPath,
                Path.Combine(AppContext.BaseDirectory, "SingBoxWinUI.exe"),
                Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"),
            };

            foreach (var path in candidates)
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    continue;
                }

                var count = ExtractIconExW(path, 0, out var large, out var small, 1);
                if (count > 0)
                {
                    if (small != IntPtr.Zero)
                    {
                        if (large != IntPtr.Zero) DestroyIcon(large);
                        return small;
                    }

                    if (large != IntPtr.Zero)
                    {
                        return large;
                    }
                }
            }
        }
        catch (Exception)
        {
            // 落到系统默认图标
        }

        shared = true;
        return LoadIconW(IntPtr.Zero, (IntPtr)IdiApplication);
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, IntPtr itemId, string? item);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hWnd, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}
