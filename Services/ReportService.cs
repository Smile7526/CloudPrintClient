using CloudPrintClient.Models;
using CloudPrintClient.Utils;

namespace CloudPrintClient.Services;

/**上报先落盘outbox再投递*/
public class ReportService : IDisposable
{
    /**outbox上限500，优先丢非结果*/
    private const int MaxOutboxSize = 500;
    /**outbox条目最长保留24小时*/
    private const long MaxOutboxAgeMs = 24L * 60 * 60 * 1000;
    /**退避逐级增至60秒封顶*/
    private static readonly int[] RetryDelayMs = { 1000, 3000, 9000, 20000, 60000 };
    /**幂等LRU容量5000*/
    private const int IdempotencyCacheSize = 5000;
    /**内存兜底队列容量200*/
    private const int FallbackCapacity = 200;
    /**每分钟重开数据库防刷屏*/
    private const long StoreRetryIntervalMs = 60_000;
    /**连续不可达5次提前结束本轮*/
    private const int MaxUnreachableStreakPerRound = 5;

    private readonly CloudConnectionService _cloud;
    private readonly ConfigService _config;
    private readonly object _lock = new();
    /**共享本地小数据库*/
    private readonly LocalDb _db;
    /**自建库随服务释放*/
    private readonly bool _ownsDb;
    /**仅默认库路径迁移旧outbox*/
    private readonly bool _migrateLegacyOutbox;

    /**SQLite中的outbox*/
    private ReportOutboxStore? _store;
    /**库不可用时的有界内存兜底*/
    private readonly List<OutboxEntry> _fallback = new();
    private long _lastStoreTryTicks;

    /**打印结果上报幂等护栏*/
    private readonly ReportIdempotencyGuard _guard = new(IdempotencyCacheSize);

    private CancellationTokenSource? _cts;
    private Task? _worker;
    /**投递互斥，等待中不可释放*/
    private readonly SemaphoreSlim _deliverMutex = new(1, 1);
    private long _nextItemId;
    private int _droppedCount;

    /**待投递事件数，供UI展示*/
    public int PendingCount
    {
        get
        {
            lock (_lock)
            {
                if (_store == null) return _fallback.Count;
                try { return _store.Count(); }
                catch (Exception ex)
                {
                    Log.Warn("Report", $"读取待投递数量失败: {ex.Message}");
                    return _fallback.Count;
                }
            }
        }
    }

    /**累计丢弃事件数，供诊断*/
    public int DroppedCount => _droppedCount;

    /**outbox存储后端诊断信息*/
    public string StorageBackend => _store != null ? $"SQLite 数据库 {_store.DbPath}" : "内存兜底（数据库不可用）";

    /**本地数据库实例，供诊断*/
    public LocalDb Database => _db;

    /**共享库，旧outbox仅默认路径迁移*/
    public ReportService(ConfigService config, CloudConnectionService cloud, LocalDb? db = null, bool migrateLegacyOutbox = true)
    {
        _config = config;
        _cloud = cloud;
        _db = db ?? new LocalDb(AppPaths.DbFile);
        _ownsDb = db == null;
        _migrateLegacyOutbox = migrateLegacyOutbox && string.Equals(_db.DbPath, AppPaths.DbFile, StringComparison.OrdinalIgnoreCase);
    }

    internal void RecordSignatureDecision(DeviceFingerprintReportData data)
    {
        EnsureStore();
        _ = ReportAsync(ReportEventType.DeviceFingerprintChanged, data);
    }

    public void Start()
    {
        if (_worker != null) return;
        EnsureStore();
        MigrateLegacyOutboxIfAny();
        _cts = new CancellationTokenSource();
        _worker = Task.Run(() => DeliverLoopAsync(_cts.Token));
    }


    /**新一轮业务下发开始时重置该 ID，内部打印重试不重置*/
    internal void BeginAttempt(string id) { lock (_lock) _guard.Forget(id); }
    internal void ClearAttempts() { lock (_lock) _guard.Clear(); }
    internal object? CaptureAttempt(string id) { lock (_lock) return _guard.Current(id); }

    internal Task ConfirmAsync(PrintTaskReportData result, object? owner)
    {
        lock (_lock)
        {
            if (owner == null || !ReferenceEquals(owner, _guard.Current(result.TaskId))) return Task.CompletedTask;
            return ReportAsync(ReportEventType.PrintTaskResult, result);
        }
    }

    public Task ReportAsync(ReportEventType eventType, object data)
    {
        var envelope = ReportEnvelope.Create(eventType, _config.Config.ClientId, data);
        string json = Json.Serialize(envelope);

        lock (_lock)
        {
            if (IsSuppressedLocked(eventType, data)) return Task.CompletedTask;
            PersistLocked(json, eventType);
        }
        return Task.CompletedTask;
    }

    /**落盘优先写库，失败入内存兜底*/
    private void PersistLocked(string json, ReportEventType eventType)
    {
        if (_store != null)
        {
            try
            {
                EvictIfNeededLocked();
                _store.Enqueue(json, eventType, DateTime.UtcNow);
                if (eventType == ReportEventType.PrintTaskResult)
                    Log.Debug("Report", $"打印结果已写入 outbox 数据库（待投递 {PendingCount} 条）");
                return;
            }
            catch (Exception ex)
            {
                Log.Error("Report", $"outbox 数据库写入失败，降级为内存兜底: {ex.Message}");
                CloseStoreLocked();
            }
        }

        /**内存兜底有界，恢复后导入*/
        if (_fallback.Count >= FallbackCapacity)
        {
            _fallback.RemoveAt(0);
            _droppedCount++;
            Log.Error("Report", $"内存兜底队列已满 {FallbackCapacity}，丢弃最旧事件（数据库不可用）: {eventType}");
        }
        _fallback.Add(new OutboxEntry
        {
            Id = --_nextItemId,              /**负数ID标识尚未入库条目*/
            Json = json,
            EventType = eventType.ToString(),
            CreatedUtc = DateTime.UtcNow,
            NextAttemptUtc = DateTime.UtcNow
        });
    }

    /**终态后结果丢弃，非终态按状态去重*/
    private bool IsSuppressedLocked(ReportEventType eventType, object data)
    {
        if (eventType != ReportEventType.PrintTaskResult || data is not PrintTaskReportData r)
            return false;
        if (!_guard.ShouldSuppress(r)) return false;
        Log.Warn("Report", $"taskId {r.TaskId} 的结果上报被幂等护栏拦截（finalStatus={r.FinalStatus}，累计拦截 {_guard.SuppressedCount} 次）", r.TaskId);
        return true;
    }

    /**超限先淘汰最旧非打印结果*/
    private void EvictIfNeededLocked()
    {
        if (_store == null) return;
        try
        {
            int count = _store.Count();
            if (count < MaxOutboxSize) return;

            int need = count - MaxOutboxSize + 1;
            int removed = _store.DeleteOldestNonCritical(need);
            if (removed < need)
            {
                int rest = need - removed;
                removed += _store.DeleteOldest(rest);
                Log.Error("Report", $"outbox 已达上限 {MaxOutboxSize} 且队列以打印结果为主，额外丢弃 {rest} 条最旧事件");
            }
            _droppedCount += removed;
            Log.Error("Report", $"outbox 已达上限 {MaxOutboxSize}，淘汰最旧事件 {removed} 条");
        }
        catch (Exception ex)
        {
            Log.Warn("Report", $"outbox 容量检查失败: {ex.Message}");
        }
    }

    /**退出前排水并等待outbox清空*/
    public async Task<bool> FlushAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (PendingCount == 0) return true;
            /**不等节拍主动投递一轮*/
            TimeSpan remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) break;
            using var roundCts = new CancellationTokenSource(remaining);
            try { await DeliverOnceAsync(roundCts.Token); }
            catch (OperationCanceledException) { break; }   /**等锁超时放弃，剩余已持久化*/
            catch (Exception ex) { Log.Warn("Report", $"退出排水投递异常: {ex.Message}"); }
            if (PendingCount == 0) return true;
            await Task.Delay(200);
        }
        Log.Warn("Report", $"退出排水超时，仍有 {PendingCount} 条事件已持久化在数据库中，下次启动续投");
        return PendingCount == 0;
    }


    /**返回outbox快照供积压详情*/
    public List<OutboxSnapshotItem> GetOutboxSnapshot()
    {
        lock (_lock)
        {
            try
            {
                var rows = _store != null ? _store.Snapshot() : new List<OutboxEntry>(_fallback);
                return rows.Select(i => new OutboxSnapshotItem
                {
                    EventType = i.EventType,
                    CreatedUtc = i.CreatedUtc,
                    Attempts = i.Attempts,
                    NextAttemptUtc = i.NextAttemptUtc,
                    Detail = ExtractDetail(i.Json)
                }).ToList();
            }
            catch (Exception ex)
            {
                Log.Warn("Report", $"读取 outbox 快照失败: {ex.Message}");
                return new List<OutboxSnapshotItem>();
            }
        }
    }

    /**手动清空积压，返回清理条数*/
    public int ClearOutbox(string reason)
    {
        int count;
        lock (_lock)
        {
            count = _fallback.Count;
            _fallback.Clear();
            if (_store != null)
            {
                try { count += _store.ClearAll(); }
                catch (Exception ex) { Log.Error("Report", $"清理 outbox 数据库失败: {ex.Message}"); }
            }
            if (count > 0) _droppedCount += count;
        }
        if (count > 0)
            Log.Warn("Report", $"用户手动清理上报积压：丢弃 {count} 条已持久化待投递事件（原因：{reason}）");
        return count;
    }

    /**提取事件摘要，失败截断JSON*/
    private static string ExtractDetail(string json)
    {
        try
        {
            if (Newtonsoft.Json.Linq.JObject.Parse(json)?["data"] is Newtonsoft.Json.Linq.JObject data)
            {
                string? taskId = (string?)data["taskId"];
                if (!string.IsNullOrEmpty(taskId))
                    return $"taskId={taskId}" + OptionalField(data["finalStatus"], ", finalStatus=");
                string? state = (string?)data["state"];
                if (!string.IsNullOrEmpty(state))
                    return $"state={state}" + OptionalField(data["reason"], ", reason=");
                string? printer = (string?)data["printerName"];
                if (!string.IsNullOrEmpty(printer)) return $"printer={printer}";
            }
        }
        catch { /**摘要解析失败退回截断JSON*/ }
        return json.Length > 96 ? json.Substring(0, 96) + "…" : json;
    }

    private static string OptionalField(Newtonsoft.Json.Linq.JToken? token, string prefix)
    {
        string? v = (string?)token;
        return string.IsNullOrEmpty(v) ? "" : prefix + v;
    }


    private async Task DeliverLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                EnsureStoreIfDue();
                ImportFallbackIfStoreReady();
                await DeliverOnceAsync(ct);
                await Task.Delay(500, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log.Error("Report", "投递循环异常", ex: ex);
                try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    /**持互斥投递到期条目并淘汰超期*/
    private async Task DeliverOnceAsync(CancellationToken ct)
    {
        await _deliverMutex.WaitAsync(ct);   /**取消时未持锁，勿误释放*/
        try
        {
            List<OutboxEntry> due;
            lock (_lock)
            {
                try
                {
                    PruneExpired();
                    var now = DateTime.UtcNow;
                    due = _store != null ? _store.GetDue() : _fallback.Where(item => item.NextAttemptUtc <= now).ToList();
                }
                catch (Exception ex)
                {
                    Log.Error("Report", $"读取待投递事件失败，本轮跳过: {ex.Message}");
                    CloseStoreLocked();
                    return;
                }
            }


            /**连续不可达达阈值则推迟其余条目*/
            int unreachableStreak = 0;
            foreach (var item in due)
            {
                if (ct.IsCancellationRequested) return;

                if (unreachableStreak >= MaxUnreachableStreakPerRound)
                {
                    int deferredAttempts = item.Attempts + 1;
                    UpdateEntry(item, deferredAttempts, DateTime.UtcNow.AddMilliseconds(RetryDelayFor(deferredAttempts)));
                    continue;
                }

                var outcome = await TrySendAsync(item.Json);
                if (outcome == SendOutcome.Sent)
                {
                    unreachableStreak = 0;
                    RemoveEntry(item);
                    Log.Debug("Report", $"事件投递成功（第 {item.Attempts + 1} 次尝试）: {item.EventType}");
                    continue;
                }
                /**仅不可达计入连续失败*/
                if (outcome == SendOutcome.Unreachable) unreachableStreak++;

                int attempts = item.Attempts + 1;
                UpdateEntry(item, attempts, DateTime.UtcNow.AddMilliseconds(RetryDelayFor(attempts)));
                if (attempts % 10 == 1)
                    Log.Warn("Report", $"事件投递失败（已 {attempts} 次），保留在 outbox 待重试: {item.EventType}");
            }
        }
        finally
        {
            _deliverMutex.Release();
        }
    }

    private static int RetryDelayFor(int attempts) => RetryDelayMs[Math.Min(attempts - 1, RetryDelayMs.Length - 1)];

    /**单条投递结果*/
    private enum SendOutcome
    {
        /**投递成功*/
        Sent,
        /**服务端拒绝，如重定向登录页*/
        Rejected,
        /**连不上服务端*/
        Unreachable
    }

    /**删除超保留时长的条目*/
    private void PruneExpired()
    {
        if (_store == null)
        {
            lock (_lock)
            {
                var cutoff = DateTime.UtcNow.AddMilliseconds(-MaxOutboxAgeMs);
                int removed = _fallback.RemoveAll(i => i.CreatedUtc < cutoff);
                if (removed > 0)
                {
                    _droppedCount += removed;
                    Log.Error("Report", $"内存兜底中 {removed} 条事件超过 24 小时仍投递失败，已丢弃");
                }
            }
            return;
        }

        try
        {
            int removed = _store.DeleteCreatedBefore(DateTime.UtcNow.AddMilliseconds(-MaxOutboxAgeMs));
            if (removed > 0)
            {
                _droppedCount += removed;
                Log.Error("Report", $"数据库中 {removed} 条事件超过 24 小时仍投递失败，已丢弃");
            }
        }
        catch (Exception ex) { Log.Warn("Report", $"超期事件清理失败: {ex.Message}"); }
    }

    private void RemoveEntry(OutboxEntry item)
    {
        lock (_lock)
        {
            if (_store == null || item.Id < 0)
            {
                _fallback.RemoveAll(i => i.Id == item.Id);
                return;
            }
            try { _store.Delete(item.Id); }
            catch (Exception ex) { Log.Warn("Report", $"删除已投递事件失败: {ex.Message}"); }
        }
    }

    private void UpdateEntry(OutboxEntry item, int attempts, DateTime nextAttemptUtc)
    {
        lock (_lock)
        {
            if (_store == null || item.Id < 0)
            {
                int idx = _fallback.FindIndex(i => i.Id == item.Id);
                if (idx >= 0)
                {
                    _fallback[idx].Attempts = attempts;
                    _fallback[idx].NextAttemptUtc = nextAttemptUtc;
                }
                return;
            }
            try { _store.MarkFailure(item.Id, attempts, nextAttemptUtc); }
            catch (Exception ex) { Log.Warn("Report", $"更新投递退避失败: {ex.Message}"); }
        }
    }

    private async Task<SendOutcome> TrySendAsync(string json)
    {
        /**优先走WebSocket*/
        if (await _cloud.SendTextAsync(json)) return SendOutcome.Sent;

        /**HTTP兜底投递*/
        var cfg = _config.Config.CloudServerConfig;
        if (string.IsNullOrWhiteSpace(cfg.ServerAddr))
            return SendOutcome.Rejected; /**未配置服务器则保留待续投*/
        var http = GetReportHttp();
        if (http == null) return SendOutcome.Unreachable;

        const string reportPath = "/api/client/report";
        try
        {
            /**单请求超时15s以便连接复用*/
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{cfg.HttpBaseUrl}{reportPath}")
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
            OriginPolicy.Authorize(cfg, req);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warn("Report", $"HTTP 兜底上报失败: HTTP {(int)resp.StatusCode}");
                return SendOutcome.Rejected;
            }

            /**识别登录页伪成功，保留重试*/
            var finalUri = resp.RequestMessage?.RequestUri;
            string finalPath = (finalUri?.AbsolutePath ?? reportPath).TrimEnd('/');
            string mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (!string.Equals(finalPath, reportPath, StringComparison.OrdinalIgnoreCase)
                || mediaType.IndexOf("html", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Log.Warn("Report", $"HTTP 兜底上报未被设备接口接收（最终地址 {finalPath}，响应类型 {mediaType}），按失败保留重试。" +
                                  "服务端可能把 /api/client/report 重定向到了登录页，请检查服务端设备接口配置");
                return SendOutcome.Rejected;
            }
            return SendOutcome.Sent;
        }
        catch (Exception ex)
        {
            Log.Warn("Report", $"HTTP 兜底上报异常（服务端不可达）: {ex.Message}");
            return SendOutcome.Unreachable;
        }
    }


    /**复用HTTP客户端，配置变则重建*/
    private HttpClient? _reportHttp;
    private string? _reportHttpConfigKey;

    private HttpClient? GetReportHttp()
    {
        try
        {
            string key = ReportHttpConfigKey();
            if (_reportHttp != null && string.Equals(key, _reportHttpConfigKey, StringComparison.Ordinal))
                return _reportHttp;

            _reportHttp?.Dispose();
            _reportHttp = null;
            _reportHttp = _cloud.BuildHttpClient(Timeout.InfiniteTimeSpan, allowAutoRedirect: false);
            _reportHttpConfigKey = key;
            return _reportHttp;
        }
        catch (Exception ex)
        {
            _reportHttp = null;
            _reportHttpConfigKey = null;
            Log.Warn("Report", $"创建 HTTP 兜底通道失败: {ex.Message}");
            return null;
        }
    }

    /**影响客户端的配置摘要*/
    private string ReportHttpConfigKey()
    {
        var cfg = _config.Config.CloudServerConfig;
        var proxy = cfg.ProxyConfig;
        return FormattableString.Invariant(
            $"{cfg.AllowUntrustedCertificate}|{proxy?.Enabled}|{proxy?.Address}|{proxy?.Port}|{proxy?.Username}");
    }


    /**打开数据库，失败按间隔重试*/
    private void EnsureStore()
    {
        lock (_lock)
        {
            if (_store != null) return;
            _lastStoreTryTicks = DateTime.UtcNow.Ticks;
            try
            {
                _db.Open();
                _store = new ReportOutboxStore(_db);
                Log.Info("Report", $"上报 outbox 已启用本地数据库: {_db.DbPath}");
            }
            catch (Exception ex)
            {
                Log.Error("Report", $"打开 outbox 数据库失败（暂用内存兜底，每分钟重试）: {ex.Message}");
            }
        }
    }

    /**定时重开数据库避免频繁尝试*/
    private void EnsureStoreIfDue()
    {
        lock (_lock)
        {
            if (_store != null) return;
            if (_lastStoreTryTicks != 0 &&
                (DateTime.UtcNow - new DateTime(_lastStoreTryTicks, DateTimeKind.Utc)).TotalMilliseconds < StoreRetryIntervalMs)
                return;
        }
        EnsureStore();
    }

    /**置空store走兜底，不释放共享连接*/
    private void CloseStoreLocked()
    {
        _store = null;
        _lastStoreTryTicks = DateTime.UtcNow.Ticks;
    }

    /**库恢复后先落库再清兜底*/
    private void ImportFallbackIfStoreReady()
    {
        lock (_lock)
        {
            if (_store == null || _fallback.Count == 0) return;
            try
            {
                var items = _fallback.Where(i => i.CreatedUtc >= DateTime.UtcNow.AddMilliseconds(-MaxOutboxAgeMs)).ToList();
                int n = _store.Import(items);
                _fallback.Clear();
                Log.Warn("Report", $"outbox 数据库已恢复，导入内存兜底的 {n} 条事件继续投递");
            }
            catch (Exception ex)
            {
                Log.Error("Report", $"导入内存兜底事件失败: {ex.Message}");
            }
        }
    }

    /**一次性迁移旧outbox并删原文件*/
    private void MigrateLegacyOutboxIfAny()
    {
        if (_store == null || !_migrateLegacyOutbox) return;
        if (!File.Exists(AppPaths.ReportOutboxFile)) return;
        try
        {
            var legacy = Newtonsoft.Json.JsonConvert.DeserializeObject<List<LegacyOutboxItem>>(
                File.ReadAllText(AppPaths.ReportOutboxFile)) ?? new();
            var entries = legacy
                .Where(i => !string.IsNullOrEmpty(i.Json))
                .Select(i => new OutboxEntry
                {
                    EventType = i.EventType ?? "",
                    Json = i.Json,
                    Attempts = i.Attempts,
                    CreatedUtc = i.CreatedUtc == default ? DateTime.UtcNow : i.CreatedUtc,
                    NextAttemptUtc = DateTime.UtcNow      /**迁移后立即投递不继承退避*/
                })
                .ToList();

            int n = entries.Count == 0 ? 0 : _store.Import(entries);
            File.Delete(AppPaths.ReportOutboxFile);
            Log.Warn("Report", $"已迁移 v2.2 JSON outbox → 数据库：导入 {n} 条事件，原文件已删除（{AppPaths.ReportOutboxFile}）");
        }
        catch (Exception ex)
        {
            Log.Error("Report", $"迁移旧 outbox JSON 失败（保留原文件，下次启动重试）: {ex.Message}");
        }
    }

    /**旧JSON outbox结构，仅迁移*/
    private class LegacyOutboxItem
    {
        public string Json { get; set; } = "";
        public string? EventType { get; set; }
        public int Attempts { get; set; }
        public DateTime CreatedUtc { get; set; }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        /**事件已落库，退出仅等800ms*/
        try { _worker?.Wait(800); } catch { }
        _cts?.Dispose();
        lock (_lock)
        {
            /**退出前最后尝试持久化兜底事件*/
            if (_fallback.Count > 0)
            {
                try
                {
                    OpenStoreQuietly();
                    if (_store != null)
                    {
                        int n = _store.Import(_fallback);
                        Log.Warn("Report", $"退出前把内存兜底的 {n} 条事件写入数据库");
                        _fallback.Clear();
                    }
                }
                catch (Exception ex) { Log.Error("Report", $"退出前持久化内存兜底事件失败: {ex.Message}"); }
                if (_fallback.Count > 0)
                    Log.Error("Report", $"退出时仍有 {_fallback.Count} 条事件只存在于内存，未能持久化");
            }
            _store = null;
        }
        /**worker结束后释放HTTP通道*/
        try { _reportHttp?.Dispose(); } catch { }
        _reportHttp = null;
        /**仅释放自建库，注入库归调用方*/
        if (_ownsDb) { try { _db.Dispose(); } catch { } }
        GC.SuppressFinalize(this);
    }

    private void OpenStoreQuietly()
    {
        try
        {
            _db.Open();
            _store = new ReportOutboxStore(_db);
        }
        catch { _store = null; }
    }
}

/**outbox快照条目供积压详情*/
public sealed class OutboxSnapshotItem
{
    public string EventType { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public int Attempts { get; set; }
    public DateTime NextAttemptUtc { get; set; }
    /**事件摘要，含任务状态打印机*/
    public string Detail { get; set; } = "";

    public string CreatedText => CreatedUtc.ToLocalTime().ToString("MM-dd HH:mm:ss");
    public string NextAttemptText => NextAttemptUtc <= DateTime.UtcNow ? "立即" : NextAttemptUtc.ToLocalTime().ToString("HH:mm:ss");
}
