using System.Net;
using System.Printing;
using System.Text.RegularExpressions;
using CloudPrintClient.Models;
using CloudPrintClient.Utils;

namespace CloudPrintClient.Services;

/**打印机池管理、发现与状态轮询*/
public class PrinterService : IDisposable
{
    private readonly ConfigService _config;
    private readonly ReportService _report;
    private System.Threading.Timer? _statusTimer;
    private System.Threading.Timer? _maintenanceTimer;
    private int _maintenanceActive;
    private volatile bool _stopped;
    /**只缓存普通数据，不共享打印对象*/
    private readonly Dictionary<string, PrinterStatusInfo> _lastStatusMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<PrinterBindConfig, Task> _checks = new();

    /**硬件能力缓存5分钟，免反复读驱动*/
    private static readonly TimeSpan CapabilityCacheTtl = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, (PrinterCapability Cap, DateTime At)> _capCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _capLock = new();

    /**状态变更事件，供UI状态灯*/
    public event Action<PrinterStatusInfo>? StatusChanged;
    /**绑定变更事件，刷新UI*/
    public event Action? BindingChanged;

    public PrinterService(ConfigService config, ReportService report)
    {
        _config = config;
        _report = report;
    }

    /**绑定打印机，无默认取首台*/
    public PrinterBindConfig? BoundPrinter
    {
        get
        {
            var list = ConfiguredPrinters;
            return list.FirstOrDefault(p => p.IsDefault) ?? list.FirstOrDefault();
        }
    }

    /**打印机池快照副本，可任意持有*/
    public List<PrinterBindConfig> ConfiguredPrinters
    {
        get
        {
            lock (_poolLock)
            {
                return _config.Config.PrinterBind
                    .Where(p => !string.IsNullOrWhiteSpace(p.DevicePath))
                    .Select(p => new PrinterBindConfig
                    {
                        PrinterName = p.PrinterName,
                        DevicePath = p.DevicePath,
                        PrinterIp = p.PrinterIp,
                        IsDefault = p.IsDefault,
                        PaperSizes = new List<string>(p.PaperSizes),
                        ColorMode = p.ColorMode,
                        Duplex = p.Duplex,
                        TaskTypes = new List<string>(p.TaskTypes),
                        Priority = p.Priority
                    })
                    .ToList();
            }
        }
    }

    /**池内除默认外的备用打印机*/
    public List<PrinterBindConfig> StandbyPrinters
        => ConfiguredPrinters.Where(p => !p.IsDefault).ToList();

    /**按设备路径查池内配置*/
    public PrinterBindConfig? FindPrinter(string devicePath)
        => ConfiguredPrinters.FirstOrDefault(p => string.Equals(p.DevicePath, devicePath, StringComparison.OrdinalIgnoreCase));

    private readonly object _poolLock = new();

    /**锁内改池并保存，再刷新状态通知*/
    private void MutatePool(Action<List<PrinterBindConfig>> mutation, string what)
    {
        lock (_poolLock)
        {
            var list = _config.Config.PrinterBind;
            mutation(list);
            ConfigService.NormalizePrinterPool(_config.Config);
            SavePool();
            foreach (var old in _checks.Keys.ToList())
                if (!_config.Config.PrinterBind.Contains(old)) _checks.Remove(old);
            foreach (var path in _lastStatusMap.Keys.ToList())
                if (!_config.Config.PrinterBind.Any(p => string.Equals(p.DevicePath, path, StringComparison.OrdinalIgnoreCase)))
                    _lastStatusMap.Remove(path);
        }
        Log.Info("Printer", what);
        BindingChanged?.Invoke();
    }

    protected virtual void SavePool() => _config.Save();


    /**校验打印服务，失败先尝试自愈*/
    public void EnsureSpoolerRunning()
    {
        if (SpoolerSelfHeal.IsRunning()) return;
        try
        {
            /**自愈最长等30秒，恢复后清能力缓存*/
            if (_spoolerHeal.TryRecover(_config.Config.SelfHeal.SpoolerAutoRestart, "打印前检查") == SpoolerHealResult.Restarted)
            {
                lock (_capLock) _capCache.Clear();
                ReportSelfHeal("spoolerRestart", SpoolerSelfHeal.ServiceName, true, "打印前检查", "Print Spooler 服务已自动启动");
                return;
            }
            throw new PrintClientException(ErrorCode.PRINT_SPOOLER_STOP, "Windows 打印服务(Print Spooler)未运行");
        }
        catch (PrintClientException) { throw; }
        catch (Exception ex)
        {
            throw new PrintClientException(ErrorCode.PRINT_SPOOLER_STOP, $"打印服务状态检查失败: {ex.Message}", ex);
        }
    }


    private readonly SpoolerSelfHeal _spoolerHeal = new();
    /**Spooler宕机只记一次日志*/
    private bool _spoolerDownLogged;

    /**确保Spooler运行，失败跳过清理*/
    private bool EnsureSpoolerForPolling()
    {
        if (SpoolerSelfHeal.IsRunning())
        {
            _spoolerDownLogged = false;
            return true;
        }
        var result = _spoolerHeal.TryRecover(_config.Config.SelfHeal.SpoolerAutoRestart, "定时轮询");
        if (result == SpoolerHealResult.Restarted)
        {
            lock (_capLock) _capCache.Clear();
            ReportSelfHeal("spoolerRestart", SpoolerSelfHeal.ServiceName, true, "定时轮询", "Print Spooler 服务已自动启动");
            return true;
        }
        if (!_spoolerDownLogged)
        {
            _spoolerDownLogged = true;
            Log.Warn("Printer", $"Print Spooler 服务未运行，自动恢复未成功（{result}），暂停队列清理，服务恢复后自动继续");
        }
        return false;
    }

    /**自愈上报经outbox补投*/
    private void ReportSelfHeal(string action, string target, bool success, string trigger, string detail, string taskId = "")
        => _ = _report.ReportAsync(ReportEventType.SelfHealAction, new SelfHealReportData
        {
            Action = action, Target = target, Success = success, Trigger = trigger, Detail = detail, TaskId = taskId
        });

    /**队列清理结果*/
    public sealed class QueueCleanResult
    {
        public int Scanned { get; init; }
        public int Removed { get; init; }
        /**被清理作业的名称与原因*/
        public List<string> RemovedJobs { get; init; } = new();
        public string Summary => Removed == 0
            ? $"检查 {Scanned} 个作业，无需清理"
            : $"检查 {Scanned} 个作业，已清理 {Removed} 个：{string.Join("；", RemovedJobs)}";
    }

    /**作业无进展跟踪快照*/
    private sealed class JobProgress
    {
        public int Pages = int.MinValue;
        public DateTime SinceUtc;
    }

    /**无进展计时按设备与作业跟踪*/
    private readonly Dictionary<string, JobProgress> _jobProgress = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _jobProgressLock = new();

    /**打印或后台处理中且非异常*/
    private static bool IsJobActive(PrintJobStatus st)
        => (st.HasFlag(PrintJobStatus.Printing) || st.HasFlag(PrintJobStatus.Spooling))
           && !st.HasFlag(PrintJobStatus.Paused) && !st.HasFlag(PrintJobStatus.Error)
           && !st.HasFlag(PrintJobStatus.Offline) && !st.HasFlag(PrintJobStatus.PaperOut)
           && !st.HasFlag(PrintJobStatus.UserIntervention)
           && !st.HasFlag(PrintJobStatus.Blocked);

    // 作业名不是业务 taskId。只接受本进程登记的随机名，并绑定首次观察到的系统作业号。
    private sealed class OwnedJob
    {
        internal string Device = "";
        internal string TaskId = "";
        internal int? JobId;
        internal DateTime Expires;
    }
    private readonly Dictionary<string, OwnedJob> _ownedJobs = new(StringComparer.Ordinal);
    private readonly Queue<string> _registrationOrder = new();

    internal string RegisterDocument(string device, string taskId)
    {
        var name = "CloudPrintClient-" + Guid.NewGuid().ToString("N");
        lock (_ownedJobs)
        {
            while (_registrationOrder.Count > 0 &&
                   (_registrationOrder.Count >= 10000 || _ownedJobs[_registrationOrder.Peek()].Expires <= DateTime.UtcNow))
                _ownedJobs.Remove(_registrationOrder.Dequeue());
            _ownedJobs.Add(name, new OwnedJob { Device = device, TaskId = taskId, Expires = DateTime.UtcNow.AddHours(3) });
            _registrationOrder.Enqueue(name);
        }
        return name;
    }

    internal string? MatchDocument(string device, string? name, int id)
    {
        lock (_ownedJobs)
        {
            if (string.IsNullOrEmpty(name) || id <= 0 || !_ownedJobs.TryGetValue(name!, out var job)
                || job.Expires <= DateTime.UtcNow || !StringComparer.OrdinalIgnoreCase.Equals(device, job.Device)) return null;
            job.JobId ??= id;
            return job.JobId == id ? job.TaskId : null;
        }
    }

    internal string? MatchDocument(string device, PrintSystemJobInfo job) =>
        MatchDocument(device, job.JobName, job.JobIdentifier) ?? MatchDocument(device, job.Name, job.JobIdentifier);

    /**清理出错或卡住的队列作业*/
    public QueueCleanResult CleanQueueJobs(string devicePath, string printerName, string trigger, bool manual = false)
    {
        var settings = _config.Config.SelfHeal;
        if (!settings.QueueAutoClean && !manual)
            return new QueueCleanResult();
        if (!SpoolerSelfHeal.IsRunning()) return new QueueCleanResult();
        using var session = OpenQueue(devicePath);
        if (session == null) return new QueueCleanResult();
        var queue = session.Queue;

        int scanned = 0;
        var removed = new List<string>();
        string taskId = "";
        try
        {
            queue.Refresh();
            /**队列状态报忙即视为在出纸*/
            var qs = queue.QueueStatus;
            bool printerBusy = qs.HasFlag(PrintQueueStatus.Busy) || qs.HasFlag(PrintQueueStatus.Printing) || qs.HasFlag(PrintQueueStatus.Processing);
            bool queueBlocked = qs.HasFlag(PrintQueueStatus.Error);
            const PrintQueueStatus waiting = PrintQueueStatus.Paused | PrintQueueStatus.Offline |
                PrintQueueStatus.PaperOut | PrintQueueStatus.PaperJam | PrintQueueStatus.DoorOpen |
                PrintQueueStatus.UserIntervention | PrintQueueStatus.ManualFeed | PrintQueueStatus.PaperProblem;
            bool waitingForUser = (qs & waiting) != 0;
            int stuckMinutes = settings.StuckJobMinutes;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DateTime headTime = DateTime.MaxValue;
            /**先找队首有效作业提交时间*/
            using (var jobs = queue.GetPrintJobInfoCollection())
            {
                foreach (PrintSystemJobInfo job in jobs)
                {
                    try
                    {
                        var st = job.JobStatus;
                        if (st.HasFlag(PrintJobStatus.Paused) || st.HasFlag(PrintJobStatus.Error)) continue;
                        if (job.TimeJobSubmitted < headTime) headTime = job.TimeJobSubmitted;
                    }
                    catch { }
                }
            }

            /**再判定清理，using内逐个释放*/
            using (var jobs = queue.GetPrintJobInfoCollection())
            {
                foreach (PrintSystemJobInfo job in jobs)
                {
                    string name;
                    PrintJobStatus st;
                    int pages;
                    DateTime submitted;
                    try
                    {
                        scanned++;
                        var owned = MatchDocument(devicePath, job);
                        if (owned == null) continue;
                        name = owned;
                        st = job.JobStatus;
                        pages = job.NumberOfPagesPrinted;
                        submitted = job.TimeJobSubmitted;
                    }
                    catch { continue; }
                    string key = devicePath + "|" + job.JobIdentifier + "|" + submitted.Ticks;
                    seen.Add(key);

                    string reason;
                    bool tracked = false;
                    const PrintJobStatus protectedStates = PrintJobStatus.Paused | PrintJobStatus.Offline |
                        PrintJobStatus.PaperOut | PrintJobStatus.UserIntervention | PrintJobStatus.Blocked |
                        PrintJobStatus.Deleting | PrintJobStatus.Deleted | PrintJobStatus.Completed | PrintJobStatus.Printed;
                    if (waitingForUser || (st & protectedStates) != 0) reason = "";
                    else if (st.HasFlag(PrintJobStatus.Error)) reason = "出错";
                    else if (stuckMinutes > 0 && IsJobActive(st) && !printerBusy && submitted == headTime)
                    {
                        /**仅队首作业参与卡住判定*/
                        tracked = true;
                        reason = JudgeStuck(key, pages, stuckMinutes);
                    }
                    else reason = "";
                    /**退出队首或状态变化即清零计时*/
                    if (!tracked) lock (_jobProgressLock) _jobProgress.Remove(key);
                    if (reason.Length == 0) continue;

                    try
                    {
                        /**Cancel即从队列移除作业*/
                        job.Refresh();
                        if (MatchDocument(devicePath, job) != name || job.TimeJobSubmitted != submitted ||
                            job.JobStatus != st || job.NumberOfPagesPrinted != pages) continue;
                        queue.Refresh();
                        if ((queue.QueueStatus & waiting) != 0) continue;
                        job.Cancel();
                        removed.Add($"{name}（{reason}）");
                        /**作业名即任务ID，仅本客户端*/
                        if (taskId.Length == 0) taskId = name;
                        Log.Warn("Printer", $"打印队列自愈：已清理 {printerName} 队列中的作业「{name}」（提交于 {submitted:HH:mm:ss}，原因：{reason}，触发：{trigger}）");
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("Printer", $"打印队列自愈：清理作业「{name}」失败: {ex.Message}");
                    }
                }
            }

            /**清理已离队的跟踪条目*/
            lock (_jobProgressLock)
            {
                foreach (var k in _jobProgress.Keys.Where(k => k.StartsWith(devicePath + "|", StringComparison.OrdinalIgnoreCase) && !seen.Contains(k)).ToList()) _jobProgress.Remove(k);
            }

            if (removed.Count == 0)
            {
                if (queueBlocked)
                    Log.Warn("Printer", $"打印机 {printerName} 的队列处于错误状态但未发现可清理的作业；若持续不出纸，可在「服务」中重启 Print Spooler");
                return new QueueCleanResult { Scanned = scanned };
            }
            queue.Refresh();
            Log.Info("Printer", $"打印队列自愈完成：{printerName} 检查 {scanned} 个作业，清理 {removed.Count} 个；队列状态：{queue.QueueStatus}");
            ReportSelfHeal("queueClean", printerName, true, trigger,
                $"检查 {scanned} 个作业，清理 {removed.Count} 个：{string.Join("；", removed)}", taskId);
            App.RunOnUi(() => App.MainWindow?.NotifyAlert("queueClean", "打印队列已自动清理",
                $"打印机「{printerName}」的队列中发现 {removed.Count} 个无效作业，已清理：{string.Join("；", removed)}。"));
        }
        catch (Exception ex)
        {
            Log.Warn("Printer", $"打印队列自愈检查异常 [{printerName}]: {ex.Message}");
        }
        return new QueueCleanResult { Scanned = scanned, Removed = removed.Count, RemovedJobs = removed };
    }

    /**页数不变超阈值即判卡住*/
    private string JudgeStuck(string key, int pages, int stuckMinutes)
    {
        lock (_jobProgressLock)
        {
            if (!_jobProgress.TryGetValue(key, out var progress) || progress.Pages != pages)
            {
                _jobProgress[key] = new JobProgress { Pages = pages, SinceUtc = DateTime.UtcNow };
                return "";
            }
            return DateTime.UtcNow - progress.SinceUtc >= TimeSpan.FromMinutes(stuckMinutes) ? $"卡住（{stuckMinutes} 分钟无进展）" : "";
        }
    }

    /**扫描本机可见打印机，限时8秒*/
    public async Task<List<PrinterDevice>> ScanAsync(int timeoutMs = 8000)
    {
        var task = Task.Run(() =>
        {
            EnsureSpoolerRunning();
            var result = new List<PrinterDevice>();
            using var server = new LocalPrintServer();
            var queues = server.GetPrintQueues(new[]
            {
                EnumeratedPrintQueueTypes.Local,
                EnumeratedPrintQueueTypes.Connections
            });
            foreach (var queue in queues)
            {
                /**名称先取出，防异常时二次抛出*/
                string name = "?";
                try { name = queue.Name; } catch { }
                try
                {
                    queue.Refresh();
                    var device = BuildDevice(queue);
                    if (device != null && !string.IsNullOrEmpty(device.DevicePath))
                        result.Add(device);
                }
                catch (Exception ex)
                {
                    Log.Warn("Printer", $"枚举打印机 {name} 失败: {ex.Message}");
                }
                finally
                {
                    /**枚举出的临时队列用完即释放*/
                    try { queue.Dispose(); } catch { }
                }
            }
            return result;
        });

        var completed = await Task.WhenAny(task, Task.Delay(timeoutMs));
        if (completed != task)
            throw new PrintClientException(ErrorCode.NETWORK_TIMEOUT, $"扫描打印机超时（{timeoutMs / 1000}s）");

        var list = await task;
        Log.Info("Printer", $"扫描完成，发现 {list.Count} 台打印机");
        return list;
    }

    private PrinterDevice? BuildDevice(PrintQueue queue)
    {
        string devicePath = ResolveDevicePath(queue);
        if (string.IsNullOrEmpty(devicePath)) return null;
        var status = ReadStatus(queue);
        return new PrinterDevice
        {
            PrinterName = queue.Name,
            DevicePath = devicePath,
            PrinterIp = ResolveIp(queue),
            IsOnline = status.IsOnline,
            ScanStatus = status,
            IsNetwork = devicePath.StartsWith("\\\\", StringComparison.Ordinal)
        };
    }

    private string ResolveDevicePath(PrintQueue queue)
    {
        try
        {
            string fullName = queue.FullName ?? "";
            if (fullName.StartsWith("\\\\", StringComparison.Ordinal)) return fullName;
            string? host = null;
            try { host = queue.HostingPrintServer?.Name; } catch { }
            if (!string.IsNullOrEmpty(host) && host!.StartsWith("\\\\", StringComparison.Ordinal) && !IsLocalHost(host))
            {
                string share = queue.ShareName;
                if (string.IsNullOrEmpty(share)) share = queue.Name;
                return host.TrimEnd('\\') + "\\" + share;
            }
            return fullName;
        }
        catch
        {
            return queue.FullName ?? "";
        }
    }

    private static bool IsLocalHost(string hostingServerName)
    {
        string name = hostingServerName.TrimStart('\\');
        return string.Equals(name, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveIp(PrintQueue queue)
    {
        string[] candidates = { queue.QueuePort?.Name ?? "", queue.HostingPrintServer?.Name ?? "" };
        foreach (var c in candidates)
        {
            if (string.IsNullOrEmpty(c)) continue;
            foreach (Match m in Regex.Matches(c, @"\b(\d{1,3}\.){3}\d{1,3}\b"))
                if (IPAddress.TryParse(m.Value, out _)) return m.Value;
        }
        return "";
    }

    /**打印对象线程亲和，不能跨await*/
    internal sealed class QueueSession : IDisposable
    {
        private readonly PrintServer _server;
        public PrintQueue Queue { get; }

        public QueueSession(PrintServer server, string name)
        {
            _server = server;
            try { Queue = server.GetPrintQueue(name); }
            catch { server.Dispose(); throw; }
        }

        public void Dispose()
        {
            try { Queue.Dispose(); } catch (Exception ex) { Log.Debug("Printer", $"释放打印队列: {ex.Message}"); }
            try { _server.Dispose(); } catch (Exception ex) { Log.Debug("Printer", $"释放打印服务器: {ex.Message}"); }
        }
    }

    internal static QueueSession? OpenQueue(string devicePath)
    {
        try
        {
            if (!devicePath.StartsWith(@"\\", StringComparison.Ordinal))
                return new QueueSession(new LocalPrintServer(), devicePath);

            int idx = devicePath.IndexOf('\\', 2);
            if (idx <= 2 || idx == devicePath.Length - 1) return null;
            return new QueueSession(new PrintServer(devicePath.Substring(0, idx)), devicePath.Substring(idx + 1));
        }
        catch (Exception ex)
        {
            Log.Debug("Printer", $"获取打印机队列失败 [{devicePath}]: {ex.Message}");
            return null;
        }
    }

    protected virtual PrinterStatusInfo ReadCurrentStatus(string devicePath)
    {
        using var session = OpenQueue(devicePath);
        if (session == null) return UnknownStatus(devicePath);
        session.Queue.Refresh();
        var status = ReadStatus(session.Queue);
        status.DevicePath = devicePath;
        return status;
    }

    private static PrinterStatusInfo UnknownStatus(string path) => new() { DevicePath = path, IsUnknown = true };


    /**加入打印机池并上报绑定变化*/
    public async Task BindAsync(PrinterDevice device)
    {
        bool online = device.IsOnline;
        string error = "";
        bool success = true;
        try
        {
            if (string.IsNullOrWhiteSpace(device.DevicePath))
                throw new PrintClientException(ErrorCode.PRINTER_OFFLINE, "打印机缺少设备路径，无法加入打印机池");

            string role = "备用打印机";
            MutatePool(list =>
            {
                var existing = list.FirstOrDefault(p => string.Equals(p.DevicePath, device.DevicePath, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.PrinterName = device.PrinterName;
                    existing.PrinterIp = device.PrinterIp;
                    role = existing.IsDefault ? "默认打印机" : role;
                }
                else
                {
                    role = list.Count == 0 ? "默认打印机" : role;
                    list.Add(new PrinterBindConfig
                    {
                        PrinterName = device.PrinterName, DevicePath = device.DevicePath, PrinterIp = device.PrinterIp, IsDefault = list.Count == 0
                    });
                }
            }, $"打印机加入打印机池: {device.PrinterName} [{device.DevicePath}]，角色：{role}");
        }
        catch (Exception ex)
        {
            success = false;
            error = ex.Message;
            Log.Error("Printer", "加入打印机池失败", ex: ex);
        }

        await _report.ReportAsync(ReportEventType.PrinterBindChanged, new PrinterBindReportData
        {
            BindSuccess = success,
            PrinterName = device.PrinterName,
            DevicePath = device.DevicePath,
            PrinterIp = device.PrinterIp,
            IsBind = true,
            ErrorMsg = error,
            PrinterOnline = online
        });
        if (!success) throw new InvalidOperationException(error);
        RequestStatusRefresh();
    }

    /**移出打印机池，默认自动顺延*/
    public async Task RemoveAsync(string devicePath, string reason)
    {
        if (string.IsNullOrWhiteSpace(devicePath)) return;
        PrinterBindConfig? removed;
        lock (_poolLock)
        {
            removed = _config.Config.PrinterBind
                .FirstOrDefault(p => string.Equals(p.DevicePath, devicePath, StringComparison.OrdinalIgnoreCase));
        }
        if (removed == null) return;

        MutatePool(list => list.RemoveAll(p => string.Equals(p.DevicePath, removed.DevicePath, StringComparison.OrdinalIgnoreCase)),
            $"打印机移出打印机池: {removed.PrinterName} [{removed.DevicePath}]，原因: {reason}");
        lock (_capLock) _capCache.Remove(removed.DevicePath);

        await _report.ReportAsync(ReportEventType.PrinterBindChanged, new PrinterBindReportData
        {
            BindSuccess = true,
            PrinterName = removed.PrinterName,
            DevicePath = removed.DevicePath,
            PrinterIp = removed.PrinterIp,
            IsBind = false,
            ErrorMsg = reason,
            PrinterOnline = false
        });
    }

    /**设为池内默认打印机*/
    public void SetDefaultAsync(string devicePath)
    {
        var target = FindPrinter(devicePath);
        if (target == null) throw new PrintClientException(ErrorCode.NO_BIND_PRINTER, "该打印机不在打印机池内");
        MutatePool(list =>
        {
            foreach (var p in list) p.IsDefault = string.Equals(p.DevicePath, devicePath, StringComparison.OrdinalIgnoreCase);
        }, $"默认打印机变更为: {target.PrinterName} [{target.DevicePath}]");
        RequestStatusRefresh();
    }

    /**更新路由属性并保存*/
    public void UpdateRoutingAsync(string devicePath, Action<PrinterBindConfig> apply, string what)
    {
        lock (_poolLock)
        {
            var target = _config.Config.PrinterBind
                .FirstOrDefault(p => string.Equals(p.DevicePath, devicePath, StringComparison.OrdinalIgnoreCase));
            if (target == null) throw new PrintClientException(ErrorCode.NO_BIND_PRINTER, "该打印机不在打印机池内");
            apply(target);
        }
        MutatePool(_ => { }, what);
    }

    /**绑定打印机是否在线*/
    public bool IsBoundPrinterOnline()
    {
        var bound = BoundPrinter;
        return bound != null && IsPrinterOnline(bound.DevicePath);
    }

    /**校验实际出纸打印机是否在线*/
    public bool IsPrinterOnline(string devicePath)
    {
        if (string.IsNullOrEmpty(devicePath)) return false;
        try { return ReadCurrentStatus(devicePath).IsOnline; }
        catch { return false; }
    }


    /**读取硬件能力，失败返回全兜底*/
    public PrinterCapability GetCapabilities(string devicePath)
    {
        var cap = new PrinterCapability { DevicePath = devicePath, SupportsColor = true, SupportsDuplex = false };
        try
        {
            using var session = OpenQueue(devicePath);
            var queue = session?.Queue ?? throw new PrintClientException(ErrorCode.PRINTER_OFFLINE, "打印机不可用");
            queue.Refresh();
            cap.PrinterName = queue.Name;
            var caps = queue.GetPrintCapabilities();

            cap.SupportedPaperSizes = caps.PageMediaSizeCapability
                .Select(p => MapMediaSizeName(p.PageMediaSizeName))
                .Where(s => s != null).Distinct().ToList()!;

            cap.SupportsDuplex = caps.DuplexingCapability.Any(d => d != Duplexing.Unknown);
            cap.SupportedDuplexModes = caps.DuplexingCapability.Select(d => d switch
            {
                Duplexing.TwoSidedLongEdge => "LongEdge",
                Duplexing.TwoSidedShortEdge => "ShortEdge",
                Duplexing.OneSided => "None",
                _ => ""
            }).Where(s => s != "").ToList();

            cap.SupportsColor = caps.OutputColorCapability.Any(c => c == OutputColor.Color);
            cap.ReadSucceeded = true;
        }
        catch (Exception ex)
        {
            Log.Warn("Printer", $"读取打印机硬件能力失败 [{devicePath}]: {ex.Message}，UI 将不置灰参数");
        }
        return cap;
    }

    /**带缓存读能力，失败不用于排除*/
    public PrinterCapability GetCapabilitiesCached(string devicePath)
    {
        lock (_capLock)
        {
            if (_capCache.TryGetValue(devicePath, out var hit) && DateTime.UtcNow - hit.At < CapabilityCacheTtl && hit.Cap.ReadSucceeded)
                return hit.Cap;
        }
        var cap = GetCapabilities(devicePath);
        /**仅缓存成功结果，失败下次重试*/
        if (cap.ReadSucceeded)
        {
            lock (_capLock) _capCache[devicePath] = (cap, DateTime.UtcNow);
        }
        return cap;
    }

    /**读取健康状态供路由切换*/
    public PrinterHealthInfo GetPrinterHealth(string devicePath)
    {
        if (string.IsNullOrWhiteSpace(devicePath))
            return new PrinterHealthInfo { Kind = PrinterHealthKind.Unreachable, Detail = "未配置设备路径" };
        try
        {
            var st = ReadCurrentStatus(devicePath);
            if (st.IsUnknown)
                return new PrinterHealthInfo { DevicePath = devicePath, Kind = PrinterHealthKind.Unreachable, Detail = "打印队列不可达" };
            if (!st.IsOnline && !st.HasError)
                return new PrinterHealthInfo { DevicePath = devicePath, Kind = PrinterHealthKind.Faulted, Detail = "离线" };
            var problems = new List<string>(3);
            if (st.IsOutOfPaper) problems.Add("缺纸");
            if (st.IsPaperJammed) problems.Add("卡纸");
            if (st.IsDoorOpened) problems.Add("打印机开门");
            if (st.HasError && problems.Count == 0) problems.Add("打印队列错误");
            if (problems.Count > 0)
                return new PrinterHealthInfo { DevicePath = devicePath, Kind = PrinterHealthKind.Faulted, Detail = string.Join("、", problems) };
            if (st.IsBusy)
                return new PrinterHealthInfo { DevicePath = devicePath, Kind = PrinterHealthKind.Busy, Detail = "忙（正在打印）" };
            return new PrinterHealthInfo { DevicePath = devicePath, Kind = PrinterHealthKind.Available, Detail = "空闲可用" };
        }
        catch (Exception ex)
        {
            Log.Warn("Printer", $"读取打印机健康状态失败 [{devicePath}]: {ex.Message}");
            return new PrinterHealthInfo { DevicePath = devicePath, Kind = PrinterHealthKind.Unreachable, Detail = "状态读取失败" };
        }
    }

    /**最近轮询状态，未轮询到为空*/
    public PrinterStatusInfo? GetLastStatus(string devicePath)
    {
        lock (_poolLock) return _lastStatusMap.TryGetValue(devicePath, out var st) ? st : null;
    }

    /**为任务选择出纸打印机*/
    public RouteDecision RouteTask(CloudPrintTask task, PrintEffectiveParam param)
    {
        var customPapers = _config.Config.CustomPaperSizes.Select(p => p.Name).ToList();
        return PrinterRouter.Resolve(
            task, param, ConfiguredPrinters, _config.Config.PrinterRouting,
            GetCapabilitiesCached,
            GetPrinterHealth,
            path => { using var session = OpenQueue(path); return session != null; },
            customPapers);
    }

    private static string? MapMediaSizeName(PageMediaSizeName? name) => name switch
    {
        PageMediaSizeName.ISOA4 => "A4",
        PageMediaSizeName.ISOA5 => "A5",
        PageMediaSizeName.ISOA3 => "A3",
        PageMediaSizeName.JISB5 => "B5",
        PageMediaSizeName.NorthAmericaLetter => "Letter",
        _ => null
    };


    public void StartStatusPolling()
    {
        StopStatusPolling();
        _stopped = false;
        _statusTimer = new System.Threading.Timer(_ => RequestStatusRefresh(),
            null, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        /**队列自愈独立定时运行*/
        _maintenanceTimer = new System.Threading.Timer(_ => MaintainQueues(),
            null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
    }

    public void StopStatusPolling()
    {
        _stopped = true;
        _statusTimer?.Dispose();
        _statusTimer = null;
        _maintenanceTimer?.Dispose();
        _maintenanceTimer = null;
    }

    private void MaintainQueues()
    {
        if (_stopped || Interlocked.Exchange(ref _maintenanceActive, 1) != 0) return;
        try
        {
            if (!EnsureSpoolerForPolling() || !_config.Config.SelfHeal.QueueAutoClean) return;
            foreach (var p in ConfiguredPrinters)
            {
                if (_stopped) return;
                CleanQueueJobs(p.DevicePath, p.PrinterName, "定时轮询");
            }
        }
        catch (Exception ex) { Log.Warn("Printer", $"打印队列维护异常: {ex.Message}"); }
        finally { Interlocked.Exchange(ref _maintenanceActive, 0); }
    }

    /**并发请求按绑定合并去重*/
    public void RequestStatusRefresh()
    {
        lock (_poolLock) StartChecksLocked();
    }

    private void StartChecksLocked()
    {
        if (_stopped) return;
        foreach (var p in _config.Config.PrinterBind)
        {
            if (string.IsNullOrWhiteSpace(p.DevicePath) || _checks.ContainsKey(p)) continue;
            _checks[p] = Task.Run(() => PollPrinterAsync(p));
        }
    }

    /**等待整轮刷新完成*/
    public Task RefreshStatusAsync()
    {
        lock (_poolLock)
        {
            StartChecksLocked();
            return Task.WhenAll(_checks.Values);
        }
    }

    private async Task PollPrinterAsync(PrinterBindConfig printer)
    {
        string path = printer.DevicePath;
        try
        {
            var read = Task.Run(() => ReadCurrentStatus(path));
            /**超时标未知，不中断或跨线程释放*/
            if (await Task.WhenAny(read, Task.Delay(8000)).ConfigureAwait(false) != read)
                PublishStatus(printer, UnknownStatus(path));
            PrinterStatusInfo status;
            try { status = await read.ConfigureAwait(false); }
            catch (Exception ex)
            {
                Log.Debug("Printer", $"读取队列状态异常 [{path}]: {ex.Message}");
                status = UnknownStatus(path);
            }
            PublishStatus(printer, status);
        }
        catch (Exception ex) { Log.Warn("Printer", $"刷新状态异常 [{path}]: {ex.Message}"); }
        finally { lock (_poolLock) _checks.Remove(printer); }
    }

    public void OnDeviceChanged()
    {
        lock (_capLock) _capCache.Clear();
        RequestStatusRefresh();
    }


    [System.Runtime.InteropServices.DllImport("winspool.drv", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDefaultPrinter(string printerName);

    /**设池默认打印机为系统默认*/
    public void SetBoundAsSystemDefault()
    {
        var bound = BoundPrinter ?? throw new PrintClientException(ErrorCode.NO_BIND_PRINTER, "未绑定打印机");
        SetAsSystemDefault(bound.DevicePath);
    }

    /**设指定打印机为系统默认*/
    public void SetAsSystemDefault(string devicePath)
    {
        var printer = FindPrinter(devicePath) ?? throw new PrintClientException(ErrorCode.NO_BIND_PRINTER, "该打印机不在打印机池内");
        /**Win32设置默认需打印机名称*/
        if (!SetDefaultPrinter(printer.PrinterName))
            throw new PrintClientException(ErrorCode.PRINTER_OFFLINE, $"设置系统默认打印机失败: {printer.PrinterName}");
        Log.Info("Printer", $"已设置系统默认打印机: {printer.PrinterName}");
    }

    private void PublishStatus(PrinterBindConfig bound, PrinterStatusInfo status)
    {
        lock (_poolLock)
        {
            /**绑定已变更时丢弃旧探测结果*/
            if (_stopped || !_config.Config.PrinterBind.Contains(bound)) return;
            if (_lastStatusMap.TryGetValue(bound.DevicePath, out var last) && status.SameAs(last)) return;
            _lastStatusMap[bound.DevicePath] = status;
        }
        try { StatusChanged?.Invoke(status); }
        catch (Exception ex) { Log.Warn("Printer", $"状态通知异常: {ex.Message}"); }
        /**读取失败不等于离线或解绑*/
        if (status.IsUnknown)
        {
            Log.Warn("Printer", $"暂时无法读取队列 [{bound.DevicePath}]，保留绑定并自动重试");
            return;
        }
        Log.Info("Printer", $"打印机状态变更 [{bound.PrinterName}]: online={status.IsOnline} outOfPaper={status.IsOutOfPaper} jam={status.IsPaperJammed} door={status.IsDoorOpened} busy={status.IsBusy}");
        lock (_poolLock)
            if (_stopped || !_config.Config.PrinterBind.Contains(bound)) return;
        _ = _report.ReportAsync(ReportEventType.PrinterStatusChanged, PrinterStatusReportData.From(status, bound.PrinterName));
    }

    /**由队列状态映射打印机状态*/
    public static PrinterStatusInfo ReadStatus(PrintQueue queue)
    {
        var st = queue.QueueStatus;
        return new PrinterStatusInfo
        {
            DevicePath = queue.FullName ?? "",
            IsUnknown = st.HasFlag(PrintQueueStatus.ServerUnknown) && !st.HasFlag(PrintQueueStatus.Offline),
            HasError = st.HasFlag(PrintQueueStatus.Error) && !st.HasFlag(PrintQueueStatus.Offline),
            IsOnline = !st.HasFlag(PrintQueueStatus.Offline)
                    && !st.HasFlag(PrintQueueStatus.ServerUnknown)
                    && !st.HasFlag(PrintQueueStatus.Error),
            IsOutOfPaper = st.HasFlag(PrintQueueStatus.PaperOut),
            IsPaperJammed = st.HasFlag(PrintQueueStatus.PaperJam),
            IsDoorOpened = st.HasFlag(PrintQueueStatus.DoorOpen),
            IsBusy = st.HasFlag(PrintQueueStatus.Busy) || st.HasFlag(PrintQueueStatus.Processing) || st.HasFlag(PrintQueueStatus.Printing)
        };
    }

    public void Dispose()
    {
        StopStatusPolling();
        GC.SuppressFinalize(this);
    }
}
