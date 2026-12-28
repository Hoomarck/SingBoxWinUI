using System.Globalization;
using System.Net.NetworkInformation;
using System.Text;

namespace SingBoxWinUI.Services;

/// <summary>
/// 极小的关键事件滚动日志（Core\logs\runtime-YYYYMMDD.log）。
/// 只记录生命周期和状态：进程/内核 PID、退出码、电源与网络变化、托盘注册结果、测速组数。
/// 不记录节点、订阅、地址、凭据或流量明细。任何写入失败都静默吞掉，不影响主程序。
/// </summary>
internal static class RuntimeEventLog
{
    internal const int RetentionDays = 7;
    internal const long MaxBytesPerFile = 256 * 1024;

    private const string FilePrefix = "runtime-";
    private const string FileSuffix = ".log";

    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static string? _directory;
    private static string? _lastCleanupKey;
    private static int _networkWatchersInstalled;

    public static void AppStarted() => Write("app.start");

    public static void AppExitStarted() => Write("app.exit.begin");

    public static void AppExitFinished() => Write("app.exit.done");

    public static void ProcessExit() => Write("app.process_exit");

    public static void KernelJobAssigned(bool ok, int errorCode) =>
        Write("kernel.job_assign", string.Create(
            CultureInfo.InvariantCulture,
            $"ok={ok} error={FormatCode(errorCode)}"));

    public static void DisplayChanged(int width, int height) =>
        Write("display.changed", string.Create(CultureInfo.InvariantCulture, $"size={width}x{height}"));

    public static void TrayWindowEvent(string kind, long detail = 0) =>
        Write("tray.window_event", string.Create(
            CultureInfo.InvariantCulture,
            $"event={kind} detail=0x{unchecked((ulong)detail):X}"));

    public static void KernelStarted(int pid) =>
        Write("kernel.started", string.Create(CultureInfo.InvariantCulture, $"kernel_pid={pid}"));

    public static void KernelStartFailed() => Write("kernel.start_failed");

    public static void KernelStopped(int? pid, StopOutcome outcome) =>
        Write("kernel.stopped", string.Create(CultureInfo.InvariantCulture, $"kernel_pid={FormatPid(pid)} outcome={outcome}"));

    public static void KernelExited(int pid, int exitCode) =>
        Write("kernel.exited", string.Create(CultureInfo.InvariantCulture, $"kernel_pid={pid} exit_code={exitCode}"));

    public static void KernelUnexpectedExit(int exitCode, bool autoRetry) =>
        Write("kernel.unexpected_exit", string.Create(CultureInfo.InvariantCulture, $"exit_code={exitCode} auto_retry={autoRetry}"));

    public static void KernelRestartStarted(int? pid) =>
        Write("kernel.restart.begin", string.Create(CultureInfo.InvariantCulture, $"old_kernel_pid={FormatPid(pid)}"));

    public static void KernelRestartFinished(bool running, int? pid) =>
        Write("kernel.restart.end", string.Create(CultureInfo.InvariantCulture, $"running={running} kernel_pid={FormatPid(pid)}"));

    public static void LightweightEntered() => Write("lightweight.enter");

    public static void LightweightExited() => Write("lightweight.exit");

    public static void TrayRegisterResult(bool ok, bool reregister, int errorCode) =>
        Write(reregister ? "tray.reregister" : "tray.register", string.Create(
            CultureInfo.InvariantCulture,
            $"ok={ok} error={FormatCode(errorCode)}"));

    public static void TrayProbeFailed(int errorCode) =>
        Write("tray.probe_failed", string.Create(CultureInfo.InvariantCulture, $"error={FormatCode(errorCode)}"));

    public static void AutoTestStarted(int groupCount) =>
        Write("auto_test.start", string.Create(CultureInfo.InvariantCulture, $"groups={groupCount}"));

    public static void AutoTestFinished(int groupCount) =>
        Write("auto_test.end", string.Create(CultureInfo.InvariantCulture, $"groups={groupCount}"));

    /// <summary>记录 WM_POWERBROADCAST 的 wParam；只保留事件名和原始数值，不读取负载。</summary>
    public static void SystemPowerBroadcast(long wParam)
    {
        var raw = unchecked((int)wParam);
        var name = raw switch
        {
            0x0004 => "suspend",
            0x0005 => "standby",
            0x0006 => "resume_critical",
            0x0007 => "resume_suspend",
            0x000A => "power_status_change",
            0x000B => "oem_event",
            0x0012 => "resume_automatic",
            0x8013 => "power_setting_change",
            _ => "other",
        };

        Write("power.broadcast", string.Create(CultureInfo.InvariantCulture, $"event={name} raw=0x{raw:X4}"));
    }

    /// <summary>订阅网络地址/可用性变化，仅用于记录事件；进程存活期间无需手工注销。</summary>
    public static void InstallNetworkWatchers()
    {
        if (Interlocked.Exchange(ref _networkWatchersInstalled, 1) != 0)
        {
            return;
        }

        try
        {
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        }
        catch (Exception)
        {
            // 诊断日志失败不影响网络与主程序
        }
    }

    private static void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        try
        {
            var physicalUp = 0;
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback
                    or NetworkInterfaceType.Tunnel
                    or NetworkInterfaceType.Unknown)
                {
                    continue;
                }

                physicalUp++;
            }

            Write("network.address_changed", string.Create(CultureInfo.InvariantCulture, $"physical_up={physicalUp}"));
        }
        catch (Exception)
        {
            // 只记录状态，失败静默降级
        }
    }

    private static void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        try
        {
            Write("network.availability_changed", string.Create(CultureInfo.InvariantCulture, $"available={e.IsAvailable}"));
        }
        catch (Exception)
        {
            // 只记录状态，失败静默降级
        }
    }

    private static string FormatPid(int? pid) =>
        pid is int value ? value.ToString(CultureInfo.InvariantCulture) : "-";

    private static string FormatCode(int code) =>
        string.Create(CultureInfo.InvariantCulture, $"0x{unchecked((uint)code):X8}");

    private static string FormatLine(DateTimeOffset now, string eventName, string? detail = null)
    {
        var head = string.Create(
            CultureInfo.InvariantCulture,
            $"{now:yyyy-MM-dd HH:mm:ss.fff zzz} | pid={Environment.ProcessId} | {eventName}");

        return string.IsNullOrEmpty(detail) ? head + "\n" : head + " | " + detail + "\n";
    }

    private static string ResolveLogDirectory()
    {
        var directory = _directory;
        if (directory is null)
        {
            directory = Path.Combine(SingBoxService.DefaultCoreDirectory, "logs");
            _directory = directory;
        }

        return directory;
    }

    private static void Write(string eventName, string? detail = null)
    {
        try
        {
            var now = DateTimeOffset.Now;
            var directory = ResolveLogDirectory();
            var day = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var path = Path.Combine(directory, FilePrefix + day + FileSuffix);
            var line = FormatLine(now, eventName, detail);
            var resetLine = FormatLine(now, "log.file_reset", "reason=size_limit");

            lock (Gate)
            {
                Directory.CreateDirectory(directory);

                var info = new FileInfo(path);
                if (info.Exists && info.Length + Utf8NoBom.GetByteCount(line) > MaxBytesPerFile)
                {
                    // 单日文件也有硬上限：只保留最近的尾部，重置后继续记，不产生第二份文件。
                    File.WriteAllText(path, resetLine + line, Utf8NoBom);
                }
                else
                {
                    File.AppendAllText(path, line, Utf8NoBom);
                }

                var cleanupKey = directory + "|" + day;
                if (_lastCleanupKey != cleanupKey)
                {
                    PruneOldFiles(directory, now.Date);
                    _lastCleanupKey = cleanupKey;
                }
            }
        }
        catch (Exception)
        {
            // 滚动日志只用于诊断：目录不可写、磁盘满、文件被占用等都不能向外传播。
        }
    }

    private static void PruneOldFiles(string directory, DateTime today)
    {
        var oldestKept = today.AddDays(-(RetentionDays - 1));

        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, FilePrefix + "*" + FileSuffix))
            {
                var fileName = Path.GetFileNameWithoutExtension(path);
                if (!fileName.StartsWith(FilePrefix, StringComparison.Ordinal)
                    || fileName.Length != FilePrefix.Length + 8
                    || !DateTime.TryParseExact(
                        fileName.AsSpan(FilePrefix.Length),
                        "yyyyMMdd",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var fileDate))
                {
                    continue;
                }

                if (fileDate < oldestKept)
                {
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception)
                    {
                        // 单个旧文件删不掉就下次再试
                    }
                }
            }
        }
        catch (Exception)
        {
            // 清理失败不影响本次写入
        }
    }
}
