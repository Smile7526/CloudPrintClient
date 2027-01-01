using System.Diagnostics;
using System.Windows;
using CloudPrintClient.Services;
using CloudPrintClient.UI;
using Newtonsoft.Json;

namespace CloudPrintClient;

internal static class Program
{
    /**崩溃循环保护阈值*/
    private const int CrashWindowMinutes = 1;
    private const int MaxCrashesBeforeStop = 3;
    private static readonly string CrashMarkerFile = Path.Combine(AppPaths.DumpDir, "crash_marker.json");

    [STAThread]
    private static int Main(string[] args)
    {
        /**引导阶段异常兜底*/
        ConfigService? config;
        ConfigLoadStatus loadStatus;
        SingleInstanceService singleInstance;
        try
        {
            if (args.Length == 2 && args[0] == "--wait-for-exit" && int.TryParse(args[1], out int pid))
            {
                try
                {
                    using var previous = Process.GetProcessById(pid);
                    if (!previous.WaitForExit(30000)) return 4;
                }
                catch (ArgumentException) { /* 原进程已退出 */ }
            }
            config = Bootstrap(args, out loadStatus, out singleInstance);
        }
        catch (Exception ex)
        {
            ReportFatalStartupFailure(ex);
            return 3;
        }
        if (config == null) return 0;    /**信号或已有实例时退出*/

        /**注册全局异常钩子*/
        try { return RunClient(config, singleInstance, loadStatus); }
        finally
        {
            App.ExitStep("释放单实例锁", singleInstance.Dispose);
            if (App.RestartRequested) App.StartNewInstance();
        }
    }

    private static int RunClient(ConfigService config, SingleInstanceService singleInstance, ConfigLoadStatus loadStatus)
    {
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            HandleGlobalException(e.ExceptionObject as Exception ?? new Exception("Unknown"), "AppDomain");
        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            Log.Error("Global", "未观察 Task 异常", ex: e.Exception);
            e.SetObserved();
        };

        /**服务装配异常兜底*/
        try
        {
            var decision = loadStatus == ConfigLoadStatus.SignatureFail ? MainWindow.ResolveSignature(config) : null;
            if (decision?.UserAction == "exit")
            {
                // 仅本地落盘，绝不使用未信任的地址发起网络连接。
                using var db = new LocalDb(AppPaths.DbFile);
                using var cloud = new CloudConnectionService(config);
                using var report = new ReportService(config, cloud, db, migrateLegacyOutbox: false);
                report.RecordSignatureDecision(decision);
                return 0;
            }
            App.Compose(config, singleInstance);
            if (decision != null) App.Report.RecordSignatureDecision(decision);
        }
        catch (Exception ex)
        {
            ReportFatalStartupFailure(ex);
            return 3;
        }
        App.SingleInstance.ShowRequested += () => App.RunOnUi(() => App.MainWindow?.ShowFromTray());
        /**安装器退出信号处理*/
        App.SingleInstance.ExitRequested += () => App.RunOnUi(App.RequestGracefulExit);

        /**创建WPF应用并注册主题*/
        var wpfApp = new Application();
        wpfApp.Resources.MergedDictionaries.Add(
            new ResourceDictionary { Source = new Uri("pack://application:,,,/HandyControl;component/Themes/SkinDefault.xaml", UriKind.Absolute) });
        wpfApp.Resources.MergedDictionaries.Add(
            new ResourceDictionary { Source = new Uri("pack://application:,,,/HandyControl;component/Themes/Theme.xaml", UriKind.Absolute) });
        /**加载全局样式覆盖主题*/
        wpfApp.Resources.MergedDictionaries.Add(
            new ResourceDictionary { Source = new Uri("pack://application:,,,/CloudPrintClient;component/UI/Styles.xaml", UriKind.Absolute) });

        wpfApp.DispatcherUnhandledException += (s, e) =>
        {
            e.Handled = true;   /**先标记已处理防外溢*/
            HandleGlobalException(e.Exception, "WPF Dispatcher");
        };

        wpfApp.Startup += (s, e) =>
        {
            var mainWindow = new MainWindow(loadStatus);
            App.MainWindow = mainWindow;
            mainWindow.Show();
        };

        wpfApp.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        /**系统注销时按真实退出*/
        wpfApp.SessionEnding += (s, e) => App.RealExit = true;
        try { wpfApp.Run(); }
        finally { App.Shutdown(); }
        return 0;
    }

    /**应用引导流程*/
    private static ConfigService? Bootstrap(string[] args, out ConfigLoadStatus loadStatus, out SingleInstanceService singleInstance)
    {
        loadStatus = ConfigLoadStatus.Loaded;
        singleInstance = null!;
        AppPaths.EnsureDirectories();

        /**先初始化日志再读配置*/
        Log.Init(AppPaths.LogDir, "Text", "Info");

        /**配置先行加载*/
        var config = new ConfigService();
        loadStatus = config.Load();
        /**按配置重设日志级别*/
        Log.Init(AppPaths.LogDir, config.Config.LogFormat, config.Config.LogLevel);
        Log.Info("App", $"客户端启动：加载状态={loadStatus} 版本={Services.UpdateService.CurrentVersion}");

        /**安装器退出信号转发*/
        if (Array.Exists(args, a => string.Equals(a, "--exit", StringComparison.OrdinalIgnoreCase)))
        {
            SingleInstanceService.SignalExit(config.Config.ClientId);
            return null;
        }

        /**启动前检查崩溃循环*/
        if (ShouldAbortDueToCrashLoop())
        {
            ShowBlockingDialog(
                $"客户端在 {CrashWindowMinutes} 分钟内连续崩溃 {MaxCrashesBeforeStop} 次，已停止自动启动。\n" +
                "请检查日志（logs 目录）与崩溃转储（dumps 目录）后联系运维，或手动重启程序。",
                "云打印客户端", MessageBoxImage.Warning);
            return null;
        }

        /**单实例限制与唤起*/
        singleInstance = new SingleInstanceService();
        if (!singleInstance.TryAcquire(config.Config.ClientId))
        {
            Log.Info("SingleInstance", "检测到已有实例运行，唤起其主窗口后退出");
            SingleInstanceService.SignalExistingInstance(config.Config.ClientId);
            return null;
        }
        return config;
    }

    /**阻塞显示提示框*/
    private static void ShowBlockingDialog(string message, string title, MessageBoxImage image)
    {
        var ctx = App.UiContext;
        if (ctx == null || ReferenceEquals(SynchronizationContext.Current, ctx))
        {
            try { MessageBox.Show(message, title, MessageBoxButton.OK, image); } catch { }
            return;
        }
        var closed = new ManualResetEventSlim(false);
        try
        {
            ctx.Post(_ =>
            {
                try { MessageBox.Show(message, title, MessageBoxButton.OK, image); }
                catch { }
                finally { closed.Set(); }
            }, null);
        }
        catch { return; }
        closed.Wait(TimeSpan.FromMinutes(10));
    }

    /**引导失败兜底弹窗*/
    private static void ReportFatalStartupFailure(Exception ex)
    {
        try
        {
            try { Log.Error("App", "客户端引导阶段失败，无法启动", ex: ex); Log.Flush(500); } catch { }
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 启动失败: {ex}\n";
            File.AppendAllText(Path.Combine(AppPaths.LogDir, "startup-error.log"), line);
        }
        catch { }
        ShowBlockingDialog(
            $"客户端启动失败：{ex.Message}\n\n" +
            $"详情已写入日志目录：{AppPaths.LogDir}\n若反复出现，请联系运维。",
            "云打印客户端", MessageBoxImage.Error);
    }

    private static void HandleGlobalException(Exception ex, string source)
    {
        /**忽略PDFium退出异常*/
        if (IsPdfiumShutdownException(ex))
        {
            Log.Info("Global", "忽略退出阶段 PDFium 终结器异常: " + ex.Message);
            return;
        }

        /**OOM仅记录内存信息*/
        if (ex is OutOfMemoryException)
        {
            try
            {
                var proc = System.Diagnostics.Process.GetCurrentProcess();
                Log.Error("Global", $"[OOM] 内存耗尽（{source}）：" +
                    $"托管堆 {GC.GetTotalMemory(false) / 1024 / 1024}MB、" +
                    $"工作集 {proc.WorkingSet64 / 1024 / 1024}MB、" +
                    $"私有内存 {proc.PrivateMemorySize64 / 1024 / 1024}MB、" +
                    $"GC 回收 {GC.CollectionCount(2)} 次(gen2)、线程 {proc.Threads.Count} 个；" +
                    "已跳过 minidump 采集（避免二次分配），即将重启客户端");
            }
            catch { }
            RecordCrash();
            App.RestartProcess();
            return;
        }

        /**先写崩溃转储文件*/
        CrashDump.Write();

        var crashes = RecordCrash();

        Log.Error("Global", $"全局异常（{source}）: {ex.Message}" +
            (ex.InnerException != null ? $" → {ex.InnerException.GetType().Name}: {ex.InnerException.Message}" : "") +
            (ex.InnerException?.InnerException != null ? $" → {ex.InnerException.InnerException.GetType().Name}: {ex.InnerException.InnerException.Message}" : ""), ex: ex);

        /**崩溃过多停止重启*/
        if (crashes >= MaxCrashesBeforeStop)
        {
            Log.Error("Global", $"{CrashWindowMinutes} 分钟内连续崩溃 {crashes} 次，停止自动重启，弹窗提示用户");
            ClearCrashMarker();
            /**等待提示框关闭再退出*/
            ShowBlockingDialog($"客户端在 {CrashWindowMinutes} 分钟内连续崩溃 {crashes} 次，已停止自动重启。\n" +
                "详情已写入日志与 minidump，请检查后联系运维或手动重启。",
                "云打印客户端", MessageBoxImage.Error);
            try { App.Shutdown(); } catch { }
            Environment.Exit(2);
            return;
        }

        App.RestartProcess();
    }

    /**识别PDFium退出异常*/
    private static bool IsPdfiumShutdownException(Exception ex)
    {
        if (ex is not DllNotFoundException) return false;
        var stack = ex.StackTrace ?? "";
        return stack.Contains("PdfiumViewer")
            && (stack.Contains("Finalize") || stack.Contains("FPDF_Release"));
    }

    /**崩溃标记持久化*/

    private static List<DateTime> LoadCrashTimestamps()
    {
        try
        {
            if (!File.Exists(CrashMarkerFile)) return new List<DateTime>();
            var list = JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(CrashMarkerFile)) ?? new();
            return list.Select(s => DateTime.TryParse(s, out var dt) ? dt : DateTime.MinValue)
                       .Where(d => d != DateTime.MinValue).ToList();
        }
        catch { return new List<DateTime>(); }
    }

    private static int RecordCrash()
    {
        var timestamps = LoadCrashTimestamps();
        var nowUtc = DateTime.UtcNow;
        timestamps.Add(nowUtc);
        /**仅保留窗口内记录*/
        timestamps = timestamps.Where(t => (nowUtc - t).TotalMinutes <= CrashWindowMinutes).ToList();
        try
        {
            File.WriteAllText(CrashMarkerFile,
                JsonConvert.SerializeObject(timestamps.Select(t => t.ToString("o")).ToList(), Formatting.Indented));
        }
        catch { }
        return timestamps.Count;
    }

    private static bool ShouldAbortDueToCrashLoop()
    {
        var timestamps = LoadCrashTimestamps();
        var nowUtc = DateTime.UtcNow;
        timestamps = timestamps.Where(t => (nowUtc - t).TotalMinutes <= CrashWindowMinutes).ToList();
        if (timestamps.Count >= MaxCrashesBeforeStop)
        {
            ClearCrashMarker();
            return true;
        }
        return false;
    }

    private static void ClearCrashMarker()
    {
        try { if (File.Exists(CrashMarkerFile)) File.Delete(CrashMarkerFile); } catch { }
    }
}
