using System.Management;
using System.ServiceProcess;

namespace CloudPrintClient.Services;

/**单个诊断检查项结果*/
public class DiagnosticItem
{
    /**检查项名称*/
    public string Name { get; set; } = "";
    /**pass/fail/warn/skip*/
    public string Status { get; set; } = "";
    /**结果详情：关键值或失败原因*/
    public string Detail { get; set; } = "";
}

/**一键运维诊断并生成报告*/
public class DiagnosticsService
{
    private readonly ConfigService _config;
    private readonly CloudConnectionService _cloud;
    private readonly PrinterService _printer;
    private readonly ReportService _report;
    private readonly TaskQueueService _tasks;

    public DiagnosticsService(ConfigService config, CloudConnectionService cloud, PrinterService printer,
        ReportService report, TaskQueueService tasks)
    {
        _config = config;
        _cloud = cloud;
        _printer = printer;
        _report = report;
        _tasks = tasks;
    }

    public async Task<List<DiagnosticItem>> RunAsync()
    {
        var items = new List<DiagnosticItem>();
        var cfg = _config.Config.CloudServerConfig;

        if (string.IsNullOrWhiteSpace(cfg.ServerAddr))
            items.Add(new DiagnosticItem { Name = "服务器配置", Status = "fail", Detail = "服务器地址未配置" });
        else
        {
            var (ok, detail) = await _cloud.TestConnectionAsync(cfg.ServerAddr, cfg.Port, cfg.Token);
            items.Add(new DiagnosticItem { Name = "云服务连通性（HTTP ping）", Status = ok ? "pass" : "fail", Detail = detail });
        }

        if (!_cloud.IsWebSocketMode)
            items.Add(new DiagnosticItem { Name = "通信模式", Status = "pass",
                Detail = CloudConnectionService.RequiresHttpPolling ? "HTTP 轮询（系统兼容模式）" : "HTTP 轮询" });
        else try
        {
            _ = new Uri($"{cfg.WebSocketUrl}?clientId=test");
            items.Add(new DiagnosticItem { Name = "WebSocket 地址", Status = "pass", Detail = cfg.WebSocketUrl });
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItem { Name = "WebSocket 地址", Status = "fail", Detail = $"格式非法: {ex.Message}" });
        }

        /**长连接与鉴权状态，避免误判断网*/
        items.Add(new DiagnosticItem
        {
            Name = "云连接状态",
            Status = _cloud.IsAuthFailed || _cloud.State == ConnState.Failed ? "fail"
                : _cloud.State is ConnState.Connected or ConnState.PollingMode ? "pass" : "warn",
            Detail = _cloud.IsAuthFailed
                ? $"Token 失效（当前状态: {_cloud.State}），已暂停高频重连；请到「云服务配置」页更新 Token"
                : $"状态: {_cloud.State}"
        });

        /**同步执行完整网络诊断*/
        try
        {
            var net = await NetworkDiagnostics.RunAsync(cfg);
            items.Add(new DiagnosticItem { Name = "网络诊断结论", Status = net.NetworkOk ? "pass" : "fail", Detail = net.Conclusion });
            /**HTTP项已测，只补前几层*/
            items.AddRange(net.Items.Where(i => i.Name != "HTTP 接口"));
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItem { Name = "网络诊断", Status = "warn", Detail = $"执行失败: {ex.Message}" });
        }

        try
        {
            using var sc = new ServiceController("Spooler");
            bool running = sc.Status == ServiceControllerStatus.Running;
            bool autoRestart = _config.Config.SelfHeal.SpoolerAutoRestart;
            items.Add(new DiagnosticItem
            {
                Name = "Print Spooler 服务",
                Status = running ? "pass" : "fail",
                Detail = $"状态: {sc.Status}；自动重启{(autoRestart ? "已开启" : "已关闭")}" +
                         (running ? "" : autoRestart ? $"，当前进程{(SpoolerSelfHeal.IsAdmin ? "具备" : "不具备")}管理员权限（启动服务需要）" : "")
            });
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItem { Name = "Print Spooler 服务", Status = "fail", Detail = $"查询失败: {ex.Message}" });
        }

        var freeMb = TempFileManager.GetFreeDiskMb();
        items.Add(new DiagnosticItem
        {
            Name = "磁盘可用空间",
            Status = freeMb < 0 ? "warn" : freeMb < 200 ? "fail" : "pass",
            Detail = freeMb < 0 ? "读取失败" : $"{freeMb}MB 可用（下限 200MB）"
        });

        try
        {
            if (File.Exists(AppPaths.ConfigFile))
            {
                string raw = File.ReadAllText(AppPaths.ConfigFile);
                var parsed = Newtonsoft.Json.JsonConvert.DeserializeObject<Models.AppConfig>(raw);
                string sig = File.Exists(AppPaths.ConfigSigFile) ? File.ReadAllText(AppPaths.ConfigSigFile).Trim() : "";
                bool valid = parsed != null && !string.IsNullOrEmpty(sig) && SecurityHelper.VerifySignature(raw, parsed.ClientId, sig);
                items.Add(new DiagnosticItem { Name = "配置签名校验（HMAC）", Status = valid ? "pass" : "fail", Detail = valid ? "签名一致，配置完整" : "签名不匹配或签名文件丢失" });
            }
            else
                items.Add(new DiagnosticItem { Name = "配置签名校验（HMAC）", Status = "warn", Detail = "配置文件不存在（首次启动）" });
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItem { Name = "配置签名校验（HMAC）", Status = "fail", Detail = $"校验异常: {ex.Message}" });
        }

        try
        {
            string digest = SecurityHelper.FingerprintDigest();
            items.Add(new DiagnosticItem { Name = "硬件指纹读取", Status = digest == "unavailable" ? "fail" : "pass", Detail = $"指纹摘要: {digest}" });
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItem { Name = "硬件指纹读取", Status = "fail", Detail = ex.Message });
        }

        try
        {
            bool loaded = PdfiumNative.VerifyAvailable();
            items.Add(new DiagnosticItem { Name = "pdfium.dll 依赖", Status = loaded ? "pass" : "fail", Detail = loaded ? "原生库可加载" : "pdfium.dll 缺失或加载失败（打印功能不可用）" });
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItem { Name = "pdfium.dll 依赖", Status = "fail", Detail = ex.Message });
        }

        var bound = _printer.BoundPrinter;
        if (bound == null)
            items.Add(new DiagnosticItem { Name = "绑定打印机", Status = "warn", Detail = "未绑定打印机" });
        else
        {
            bool online = _printer.IsBoundPrinterOnline();
            items.Add(new DiagnosticItem { Name = "默认打印机", Status = online ? "pass" : "fail", Detail = $"{bound.PrinterName} [{bound.DevicePath}] {(online ? "在线" : "离线/不可达")}" });
        }
        foreach (var standby in _printer.StandbyPrinters)
        {
            /**备用机离线仅提示不算故障*/
            var health = _printer.GetPrinterHealth(standby.DevicePath);
            items.Add(new DiagnosticItem
            {
                Name = "备用打印机", Status = health.Kind == PrinterHealthKind.Available ? "pass" : "warn",
                Detail = $"{standby.PrinterName} [{standby.DevicePath}] {health.Detail}；路由属性：{standby.RoutingSummary}"
            });
        }

        /**检查上报积压与存储后端*/
        try
        {
            int pending = _report.PendingCount;
            int dropped = _report.DroppedCount;
            string backend = _report.StorageBackend;
            items.Add(new DiagnosticItem
            {
                Name = "上报 outbox 积压",
                Status = dropped > 0 ? "warn" : pending == 0 ? "pass" : pending > 100 ? "warn" : "pass",
                Detail = $"待投递 {pending} 条，历史丢弃 {dropped} 条；存储：{backend}" +
                         (pending > 0 ? "（事件已持久化，网络恢复后自动续投）" : "（无积压）")
            });
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItem { Name = "上报 outbox 积压", Status = "warn", Detail = $"读取失败: {ex.Message}" });
        }

        /**内存与资源占用，判定OOM风险*/
        try
        {
            var proc = System.Diagnostics.Process.GetCurrentProcess();
            long workingSet = proc.WorkingSet64 / 1024 / 1024;
            long managed = GC.GetTotalMemory(false) / 1024 / 1024;
            long droppedLogs = Log.DroppedLines;
            bool tight = workingSet > 1024;      /**工作集超1GB提示排查*/
            items.Add(new DiagnosticItem
            {
                Name = "内存与资源占用",
                Status = tight ? "warn" : "pass",
                Detail = $"工作集 {workingSet}MB（私有 {proc.PrivateMemorySize64 / 1024 / 1024}MB）、" +
                         $"托管堆 {managed}MB、gen2 回收 {GC.CollectionCount(2)} 次、线程 {proc.Threads.Count} 个、" +
                         $"句柄 {proc.HandleCount} 个；日志队列丢弃 {droppedLogs} 条" +
                         (tight ? "（工作集偏高，建议检查是否有异常任务或自定义纸张尺寸）" : "")
            });
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItem { Name = "内存与资源占用", Status = "warn", Detail = $"读取失败: {ex.Message}" });
        }

        try
        {
            items.Add(new DiagnosticItem
            {
                Name = "本地数据库（运行态）",
                Status = "pass",
                Detail = $"{AppPaths.DbFile} · {_report.Database.DescribeTables()}"
            });
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItem { Name = "本地数据库（运行态）", Status = "warn", Detail = $"读取失败: {ex.Message}" });
        }

        try
        {
            var tasks = _tasks;
            string state = tasks.IsBlocked ? $"已阻塞（等待强制恢复，阻塞任务 {tasks.BlockedTaskId}）"
                : tasks.IsPaused ? "已暂停（用户暂停消费）" : "运行中";
            items.Add(new DiagnosticItem
            {
                Name = "任务队列状态",
                Status = tasks.IsBlocked ? "fail" : "pass",
                Detail = $"{state}；排队 {tasks.PendingCount} 条，" +
                         $"去重台账 {tasks.LedgerCount} 条（TTL {_config.Config.TaskLedgerTtlHours}h/上限 {_config.Config.TaskLedgerCapacity}，存储：{tasks.LedgerBackend}）；" +
                         $"中断任务策略 {_config.Config.InterruptedTaskPolicy}"
            });
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItem { Name = "任务队列状态", Status = "warn", Detail = $"读取失败: {ex.Message}" });
        }

        /**按部署模式说明传输安全*/
        var cloudCfg = _config.Config.CloudServerConfig;
        bool intranet = cloudCfg.IsIntranetDeployment;
        bool plaintext = !cloudCfg.Secure;
        items.Add(new DiagnosticItem
        {
            Name = "传输安全",
            Status = plaintext && !intranet ? "fail" : plaintext ? "warn" : "pass",
            Detail = plaintext && !intranet
                ? "公网部署要求 HTTPS/WSS，当前地址不符合，请修正服务器地址"
                : plaintext
                    ? "内网部署：允许 HTTP/WS 明文传输，仅限可信内网；HTTPS/WSS 仍严格校验证书"
                    : intranet
                        ? "内网部署：当前使用 HTTPS/WSS，严格校验证书（旧版跳过证书校验设置已忽略）"
                        : "公网部署：HTTPS/WSS 严格校验证书（旧版跳过证书校验设置已忽略）"
        });

        items.Add(new DiagnosticItem
        {
            Name = "环境信息",
            Status = "pass",
            Detail = $"客户端 v{UpdateService.CurrentVersion} | {System.Environment.OSVersion} | .NET {System.Environment.Version} | {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}"
        });

        return items;
    }

    /**生成可复制纯文本诊断报告*/
    public static string BuildReport(List<DiagnosticItem> items)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"===== 云打印客户端诊断报告 {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====");
        sb.AppendLine($"ClientId: {App.Config?.Config.ClientId}");
        sb.AppendLine();
        foreach (var i in items)
        {
            string mark = i.Status switch { "pass" => "✓", "fail" => "✗", "warn" => "!", _ => "-" };
            sb.AppendLine($"[{mark}] {i.Name}: {i.Detail}");
        }
        sb.AppendLine();
        sb.AppendLine("提示：请将本报告连同 logs 目录日志一并提供给运维人员。");
        return sb.ToString();
    }
}
