using CloudPrintClient.Models;

namespace CloudPrintClient.Services;

/**网络故障延迟诊断并催动重连*/
public sealed class NetworkSelfHealService
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(60);

    private readonly ConfigService _config;
    private readonly CloudConnectionService _cloud;
    private readonly ReportService _report;
    private readonly object _lock = new();
    private System.Threading.Timer? _pending;
    private int _pendingFlag;
    private int _running;
    private DateTime _lastRunUtc = DateTime.MinValue;

    /**最近一次诊断结论*/
    public string? LastConclusion { get; private set; }
    public DateTime? LastRunAt { get; private set; }

    /**诊断完成，后台线程触发*/
    public event Action<NetworkDiagnosis>? Completed;

    public NetworkSelfHealService(ConfigService config, CloudConnectionService cloud, ReportService report)
    {
        _config = config;
        _cloud = cloud;
        _report = report;
    }

    /**网络异常去抖诊断，鉴权失败除外*/
    public void OnFault(string reason)
    {
        if (!_config.Config.SelfHeal.NetworkDiagnose) return;
        if (Interlocked.CompareExchange(ref _pendingFlag, 1, 0) != 0) return;
        try
        {
            _pending?.Dispose();
            _pending = new System.Threading.Timer(_ =>
            {
                Interlocked.Exchange(ref _pendingFlag, 0);
                _ = RunAsync($"连接异常（{reason}）");
            }, null, Debounce, System.Threading.Timeout.InfiniteTimeSpan);
        }
        catch
        {
            Interlocked.Exchange(ref _pendingFlag, 0);
        }
    }

    /**网络恢复立即诊断记录链路*/
    public void OnRecovered()
    {
        if (!_config.Config.SelfHeal.NetworkDiagnose) return;
        Interlocked.Exchange(ref _pendingFlag, 0);
        try { _pending?.Dispose(); _pending = null; } catch { }
        _ = RunAsync("网络恢复");
    }

    /**执行诊断；自动限频60秒*/
    public async Task<NetworkDiagnosis?> RunAsync(string trigger, bool manual = false)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return null;
        try
        {
            if (!manual)
            {
                lock (_lock)
                {
                    if (DateTime.UtcNow - _lastRunUtc < MinInterval)
                    {
                        Log.Info("NetDiag", $"距上次网络诊断不足 {MinInterval.TotalSeconds:F0} 秒，本次跳过（触发：{trigger}）");
                        return null;
                    }
                    _lastRunUtc = DateTime.UtcNow;
                }
            }
            else lock (_lock) _lastRunUtc = DateTime.UtcNow;

            var d = await NetworkDiagnostics.RunAsync(_config.Config.CloudServerConfig);
            LastConclusion = d.Conclusion;
            LastRunAt = DateTime.Now;
            foreach (var item in d.Items)
                Log.Info("NetDiag", $"[{item.Status}] {item.Name}: {item.Detail}");
            if (d.NetworkOk) Log.Info("NetDiag", $"网络诊断结论（{trigger}）: {d.Conclusion}");
            else Log.Warn("NetDiag", $"网络诊断结论（{trigger}）: {d.Conclusion}");

            _ = _report.ReportAsync(ReportEventType.SelfHealAction, new SelfHealReportData
            {
                Action = "networkDiagnose", Target = d.Target, Success = d.NetworkOk, Trigger = trigger, Detail = d.ToText()
            });

            /**链路正常但未连上则催重连*/
            if (d.NetworkOk && (_cloud.State is ConnState.Failed or ConnState.Disconnected) && !_cloud.IsAuthFailed)
            {
                Log.Info("NetDiag", "网络链路正常但云服务未连接，立即触发重连");
                _cloud.NudgeReconnect();
            }
            Completed?.Invoke(d);
            return d;
        }
        catch (Exception ex)
        {
            Log.Warn("NetDiag", $"网络诊断执行异常: {ex.Message}");
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }
}
