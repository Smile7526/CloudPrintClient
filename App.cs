using System.Diagnostics;
using System.Windows;
using CloudPrintClient.Models;
using CloudPrintClient.Services;
using CloudPrintClient.UI;

namespace CloudPrintClient;

/**服务组合根*/
public static class App
{
    public static ConfigService Config { get; private set; } = null!;
    /**本地SQLite数据库*/
    public static LocalDb Db { get; private set; } = null!;
    public static CloudConnectionService Cloud { get; private set; } = null!;
    public static ReportService Report { get; private set; } = null!;
    public static PrinterService Printer { get; private set; } = null!;
    public static FileDownloadService Downloader { get; private set; } = null!;
    public static PrintService Print { get; private set; } = null!;
    public static TaskQueueService Tasks { get; private set; } = null!;
    public static UpdateService Update { get; private set; } = null!;
    public static DiagnosticsService Diagnostics { get; private set; } = null!;
    /**网络故障自愈服务*/
    public static NetworkSelfHealService NetworkSelfHeal { get; private set; } = null!;
    public static SingleInstanceService SingleInstance { get; private set; } = null!;
    public static HotkeyService Hotkey { get; private set; } = null!;

    /**UI同步上下文*/
    public static System.Threading.SynchronizationContext? UiContext { get; set; }
    /**主窗体引用*/
    public static MainWindow? MainWindow { get; set; }
    /**真实退出标记*/
    public static bool RealExit { get; set; }

    /**派发到UI线程*/
    public static void RunOnUi(Action action)
    {
        var ctx = UiContext;
        if (ctx != null)
        {
            ctx.Post(_ => action(), null);
            return;
        }

        /**无同步上下文时派发UI*/
        var dispatcher = MainWindow?.Dispatcher ?? System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted) dispatcher.BeginInvoke(action);
            return;
        }
        action();
    }

    /**云连接配置指纹*/
    private static string _connFingerprint = "";

    /**生成云连接配置指纹*/
    private static string ConnectionFingerprint()
    {
        try
        {
            return Newtonsoft.Json.JsonConvert.SerializeObject(Config.Config.CloudServerConfig)
                   + "|" + Config.Config.ClientId;
        }
        catch
        {
            /**计算失败按已变化处理*/
            return Guid.NewGuid().ToString("N");
        }
    }

    /**装配全部服务*/
    public static void Compose(ConfigService config, SingleInstanceService singleInstance)
    {
        Config = config;
        Db = new LocalDb(AppPaths.DbFile);
        Cloud = new CloudConnectionService(Config);
        Report = new ReportService(Config, Cloud, Db);
        Printer = new PrinterService(Config, Report);
        Downloader = new FileDownloadService(Config, Cloud);
        Print = new PrintService(Config, Printer, Downloader, Report);
        Tasks = new TaskQueueService(Config, Print, Report, Db);
        Update = new UpdateService(Config, Cloud, Tasks);
        Diagnostics = new DiagnosticsService(Config, Cloud, Printer, Report, Tasks);
        NetworkSelfHeal = new NetworkSelfHealService(Config, Cloud, Report);
        SingleInstance = singleInstance;
        Hotkey = new HotkeyService();

        /**网络异常触发自愈诊断*/
        Cloud.NetworkFaultDetected += reason => NetworkSelfHeal.OnFault(reason);
        Cloud.NetworkRestored += () => NetworkSelfHeal.OnRecovered();

        Cloud.TaskReceived += Tasks.Enqueue;
        Cloud.InvalidMessageReceived += (raw, taskId) => _ = Tasks.ReportInvalidTaskAsync(raw, taskId);

        /**仅连接参数变化时重连*/
        _connFingerprint = ConnectionFingerprint();
        Config.ConfigSaved += () =>
        {
            string current = ConnectionFingerprint();
            bool connectionIdle = Cloud?.State is ConnState.Failed or ConnState.Disconnected;
            bool fatal = Cloud?.IsFatalFailure == true;
            if (string.Equals(current, _connFingerprint, StringComparison.Ordinal) && (!connectionIdle || fatal))
            {
                Log.Info("Config", fatal
                    ? "连接处于协议/证书/配置致命错误，云配置未变化不自动重试"
                    : "保存的配置未涉及云连接参数，保持当前连接不重连");
                return;
            }
            _connFingerprint = current;
            if (Cloud != null) App.RunOnUi(() => { if (!RealExit) Cloud.Restart(); });
        };

        /**上报连接状态事件*/
        Cloud.ConnectionEvent += data => _ = Report.ReportAsync(ReportEventType.ConnectionChanged, data);

        /**连接成功上报信息与任务*/
        Cloud.ConnectedEstablished += () =>
        {
            _ = Report.ReportAsync(ReportEventType.ClientInfo, new ClientInfoReportData
            {
                ClientVersion = UpdateService.CurrentVersion,
                OsVersion = Environment.OSVersion.ToString(),
                RuntimeVersion = Environment.Version.ToString(),
                CpuArchitecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                FingerprintDigest = SecurityHelper.FingerprintDigest(),
                MachineName = Environment.MachineName
            });
            _ = Report.ReportAsync(ReportEventType.TaskSync, Tasks.BuildTaskSyncSnapshot());
        };
    }

    /**启动后台服务*/
    public static async Task StartServicesAsync()
    {
        RunStartupStep("清理临时文件", () => TempFileManager.CleanupOnStartup(Config.Config.PrintFileRetentionDays));
        RunStartupStep("更新自启动路径", AutoStartService.EnsurePathUpdated);
        RunStartupStep("启动磁盘空间监控", StartDiskSpaceMonitor);
        RunStartupStep("启动临时文件定期清理", StartTempCleanupMonitor);
        RunStartupStep("启动事件上报服务", Report.Start);
        await RunStartupStepAsync("启动任务队列", () => { Tasks.Start(); return Task.CompletedTask; });
        await RunStartupStepAsync("启动云服务连接", () => { Cloud.Start(); return Task.CompletedTask; });
        await RunStartupStepAsync("启动打印机状态轮询", () => { Printer.StartStatusPolling(); return Task.CompletedTask; });
        /**异步检查版本更新*/
        _ = Update.CheckAsync();
    }

    /**执行同步启动步骤*/
    private static void RunStartupStep(string name, Action step)
    {
        try { step(); }
        catch (Exception ex) { LogStartupStepFailure(name, ex); }
    }

    /**执行异步启动步骤*/
    private static async Task RunStartupStepAsync(string name, Func<Task> step)
    {
        try { await step(); }
        catch (Exception ex) { LogStartupStepFailure(name, ex); }
    }

    private static void LogStartupStepFailure(string name, Exception ex)
        => Log.Error("App", $"后台服务启动步骤「{name}」失败（已跳过该步骤，其余服务继续启动）", ex: ex);

    private static void ReportPendingFingerprintEvent()
    {
    }

    private static System.Threading.Timer? _diskSpaceTimer;

    /**磁盘空间定时监控*/
    private static void StartDiskSpaceMonitor()
    {
        _diskSpaceTimer?.Dispose();
        /**静态字段保持定时器存活*/
        _diskSpaceTimer = new System.Threading.Timer(_ =>
        {
            try
            {
                long mb = TempFileManager.GetFreeDiskMb();
                if (mb < 0) return;
                if (mb < 200 && !_diskWarned)
                {
                    _diskWarned = true;
                    Log.Error("Disk", $"本地磁盘空间不足（剩余 {mb}MB），日志/临时 PDF/下载文件写入将失败");
                    _ = Report.ReportAsync(ReportEventType.DiskSpaceLow, new DiskSpaceReportData { Drive = AppPaths.TempDir.Substring(0, 3), FreeMb = mb });
                    RunOnUi(() => MainWindow?.NotifyAlert("diskFull", "磁盘空间不足", $"本地磁盘剩余 {mb}MB，已低于 200MB 阈值，请清理磁盘后继续。"));
                }
                else if (mb >= 300 && _diskWarned)
                {
                    _diskWarned = false;
                    Log.Info("Disk", $"磁盘空间已恢复（剩余 {mb}MB）");
                }
            }
            catch (Exception ex) { Log.Warn("Disk", $"磁盘监控异常: {ex.Message}"); }
        }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
    }
    private static bool _diskWarned;

    private static System.Threading.Timer? _tempCleanupTimer;

    /**定期清理过期临时文件*/
    private static void StartTempCleanupMonitor()
    {
        _tempCleanupTimer?.Dispose();
        _tempCleanupTimer = new System.Threading.Timer(_ =>
        {
            try
            {
                int removed = TempFileManager.CleanupStaleFiles(AppPaths.TempDir, Config.Config.PrintFileRetentionDays);
                if (removed > 0) Log.Info("Temp", $"定期清理下载目录完成：删除过期文件 {removed} 个");
            }
            catch (Exception ex) { Log.Warn("Temp", $"定期清理下载目录异常: {ex.Message}"); }
        }, null, TimeSpan.FromMinutes(5), TimeSpan.FromHours(1));
    }

    /**幂等停止全部服务*/
    internal static void ExitStep(string name, Action action)
    {
        try { action(); }
        catch (Exception ex) { try { Log.Error("App", $"退出步骤失败：{name}", ex: ex); } catch { } }
    }

    private static void ReleaseUi()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) Hotkey?.Dispose();
        else if (!dispatcher.HasShutdownStarted) dispatcher.BeginInvoke(new Action(() => Hotkey?.Dispose()));
    }

    public static void Shutdown()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
        {
            // 系统注销时 WPF 可能先结束消息循环；主线程不能提前释放互斥量。
            if (!_shutdownTimedOut && !_shutdownDone.Wait(TimeSpan.FromSeconds(8))) RestartRequested = false;
            return;
        }
        RealExit = true;
        ExitStep("释放热键", ReleaseUi);
        try { ShutdownCore(); }
        finally { _shutdownDone.Set(); }
    }

    public static void BeginShutdown(Action onCompleted, TimeSpan? hardTimeout = null)
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0) return;
        RealExit = true;
        var timeout = hardTimeout ?? TimeSpan.FromSeconds(8);
        ExitStep("释放热键", ReleaseUi);
        new Thread(() =>
        {
            try { ShutdownCore(); }
            finally { _shutdownDone.Set(); }
        }) { IsBackground = true, Name = "GracefulShutdown" }.Start();
        new Thread(() =>
        {
            if (!_shutdownDone.Wait(timeout))
            {
                _shutdownTimedOut = true;
                RestartRequested = false;
                ExitStep("记录退出超时", () => Log.Warn("App", "退出超时，本次取消自动重启"));
            }
            RunOnUi(onCompleted);
        }) { IsBackground = true, Name = "ExitWatchdog" }.Start();
    }

    private static void ShutdownCore()
    {
        ExitStep("停止磁盘监控", () => _diskSpaceTimer?.Dispose());
        ExitStep("停止临时文件清理", () => _tempCleanupTimer?.Dispose());
        ExitStep("停止配置保存", () => Config?.StopSaving());
        ExitStep("停止云连接", () => Cloud?.Stop());
        ExitStep("停止打印机轮询", () => Printer?.StopStatusPolling());
        ExitStep("保存队列", () => Tasks?.Dispose());
        ExitStep("投递剩余事件", () =>
        {
            if (Report == null) return;
            var flush = Report.FlushAsync(TimeSpan.FromSeconds(2));
            bool drained = flush.Wait(TimeSpan.FromSeconds(2.5)) && flush.Result;
            Log.Info("App", drained ? "退出排水完成" : "退出排水未完成，请核对未投递事件");
        });
        ExitStep("释放上报服务", () => Report?.Dispose());
        ExitStep("释放打印机", () => Printer?.Dispose());
        ExitStep("释放云连接", () => Cloud?.Dispose());
        ExitStep("关闭数据库", () => Db?.Dispose());
        ExitStep("刷新日志", () => Log.Flush(600));
    }

    private static int _shutdownStarted;
    private static volatile bool _shutdownTimedOut;
    private static readonly ManualResetEventSlim _shutdownDone = new(false);
    /**等待退出后重启标记*/
    public static bool RestartRequested { get; set; }

    /**崩溃时立即重启*/
    public static void RestartProcess()
    {
        StartNewInstance();
        Environment.Exit(0);
    }

    /**优雅重启客户端*/
    public static void RequestGracefulRestart()
    {
        if (Volatile.Read(ref _shutdownStarted) != 0) return;
        RestartRequested = true;
        RealExit = true;
        MainWindow?.Dispatcher.BeginInvoke(new Action(() => MainWindow?.Close()));
    }

    /**优雅退出不重启*/
    public static void RequestGracefulExit()
    {
        RealExit = true;
        MainWindow?.Dispatcher.BeginInvoke(new Action(() => MainWindow?.Close()));
    }

    /**启动新客户端进程*/
    public static void StartNewInstance()
    {
        try
        {
            string? exe = RuntimeCompat.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            Log.Info("App", "重启客户端：启动新进程 " + exe);
            Process.Start(exe, "--wait-for-exit " + Process.GetCurrentProcess().Id);
        }
        catch (Exception ex)
        {
            Log.Error("App", "重启进程失败", ex: ex);
        }
    }
}
