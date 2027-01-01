using CloudPrintClient.Models;
using CloudPrintClient.Utils;

namespace CloudPrintClient.Services;

/**任务队列：串行打印与持久化去重*/
public class TaskQueueService : IDisposable
{
    /**队列上限50，溢出拒绝新任务*/
    public const int MaxQueueLength = 50;
    /**无云端过期时本地24小时过期*/
    public const int MaxTaskAgeHours = 24;
    /**软超时10分钟，仅告警不放弃*/
    public static readonly TimeSpan TaskExecutionTimeout = TimeSpan.FromMinutes(10);
    private const int MaxHistory = 50;
    /**自动重试上限硬边界*/
    private const int MaxRetryLimit = 5;

    private readonly object _lock = new();
    private readonly List<CloudPrintTask> _queue = new();
    private readonly Queue<TaskHistoryEntry> _history = new();
    private readonly ProcessedTaskLedger _ledger;
    /**未处理任务快照存储*/
    private readonly PendingTaskStore _pendingStore;
    private readonly PrintService _print;
    private readonly ReportService _report;
    private readonly ConfigService _config;

    private SemaphoreSlim? _signal;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile bool _running;
    private volatile bool _paused;
    private volatile bool _blocked;
    private volatile bool _storageFault;
    private readonly HashSet<string> _hung = new(StringComparer.Ordinal);
    public bool StorageFault => _storageFault;
    private string _blockedTaskId = "";

    public QueueJob? CurrentJob { get; private set; }
    public CloudPrintTask? CurrentTask => CurrentJob?.Task;
    public int CurrentAttempt => CurrentJob?.Attempt ?? 0;

    /**是否暂停消费，仍可入队*/
    public bool IsPaused => _paused;
    /**硬超时是否已阻塞队列*/
    public bool IsBlocked => _blocked;
    /**触发阻塞的任务ID*/
    public string BlockedTaskId => _blockedTaskId;

    /**当前任务变更，供UI状态栏*/
    public event Action<CloudPrintTask?>? CurrentTaskChanged;
    /**队列视图刷新通知*/
    public event Action? QueueViewChanged;
    public event Action<CloudPrintTask>? TaskAccepted;
    /**硬超时阻塞队列事件*/
    public event Action<string>? QueueBlocked;

    /**待处理任务数*/
    public int PendingCount { get { lock (_lock) { return _queue.Count; } } }

    /**共享本地库，空则降级文件*/
    public TaskQueueService(ConfigService config, PrintService print, ReportService report, LocalDb? db = null)
    {
        _config = config;
        _print = print;
        _report = report;
        _ledger = new ProcessedTaskLedger(config.Config.TaskLedgerTtlHours, config.Config.TaskLedgerCapacity, db);
        _pendingStore = new PendingTaskStore(db);
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_running || _storageFault) return;
            StartLocked();
        }
    }

    private void StartLocked()
    {
        _running = true;
        _signal = new SemaphoreSlim(0, 1);
        _cts = new CancellationTokenSource();

        /**加载或恢复失败时锁存故障，禁止消费及强制恢复*/
        try
        {
            _ledger.Load();
            RestorePendingTasks();
        }
        catch (Exception ex) { FailClosed(ex); }
        if (_storageFault) return;

        var ct = _cts.Token;
        WakeConsumerLocked();
        _loop = Task.Run(() => ConsumeLoopAsync(ct));
        Log.Info("Queue", "打印任务消费线程已启动");
    }

    /**启动恢复待执行，中断默认跳过*/
    private void RestorePendingTasks()
    {
        var restored = _pendingStore.LoadSnapshot();
        if (restored.Count == 0)
        {
            if (_queue.Count > 0) PersistSnapshotSafe();
            return;
        }
        string policy = (_config.Config.InterruptedTaskPolicy ?? "skip").Trim().ToLowerInvariant();

        foreach (var task in restored)
        {
            if (_ledger.Contains(task.TaskId)) continue;
            if (task.LocalState == TaskLocalState.Executing)
            {
                if (policy == "retry")
                {
                    Log.Warn("Queue", $"恢复中断任务 {task.TaskId}（断电前执行中），按策略 retry 重新入队执行", task.TaskId);
                }
                else
                {
                    /**中断不登记，业务核对后可重发*/
                    _report.BeginAttempt(task.TaskId);
                    Log.Warn("Queue", $"中断任务 {task.TaskId} 不再自动重放（策略 skip），上报 TASK_INTERRUPTED 交由云端决定", task.TaskId);
                    _ = _report.ReportAsync(ReportEventType.PrintTaskResult, new PrintTaskReportData
                    {
                        TaskId = task.TaskId,
                        Status = "failed",
                        FinalStatus = "failed",
                        ErrorCode = ErrorCode.TASK_INTERRUPTED,
                        ErrorMsg = "任务在客户端上次运行期间被中断（断电/崩溃时执行中），为避免重复打印未自动重放，请云端确认后决定是否重发"
                    });
                    AddHistoryLocked(new TaskHistoryEntry
                    {
                        TaskId = task.TaskId,
                        FileName = task.FileName,
                        Status = "failed",
                        FinalStatus = "failed",
                        ErrorCode = ErrorCode.TASK_INTERRUPTED,
                        ErrorMsg = "重启时检测到执行中被中断，已按 skip 策略跳过"
                    });
                    continue;
                }
            }
            else
            {
                Log.Info("Queue", $"恢复待执行任务 {task.TaskId}（断电前排队中），重新入队", task.TaskId);
            }
            task.LocalState = TaskLocalState.Pending;
            EnqueueCore(task, restored: true);
        }
        PersistSnapshotSafe();
        RaiseQueueViewChanged();
    }

    /**云端任务入队：去重与限流*/
    public void Enqueue(CloudPrintTask task) => EnqueueCore(task, restored: false);

    private void EnqueueCore(CloudPrintTask task, bool restored)
    {
        bool accepted = true;
        string? rejectReason = null;
        lock (_lock)
        {
            if (_storageFault || (!_running && _cts != null))
            {
                Log.Warn("Queue", "队列未运行，未接收任务", task.TaskId);
                return;
            }
            if (string.IsNullOrWhiteSpace(task.TaskId))
            {
                accepted = false;
                rejectReason = "invalid";
            }
            /**接单与恢复共用去重检查*/
            else if (CurrentTask?.TaskId == task.TaskId || _queue.Any(t => t.TaskId == task.TaskId)
                || _hung.Contains(task.TaskId) || AlreadyProcessed(task.TaskId))
            {
                accepted = false;
                rejectReason = "duplicate";
            }
            else if (!restored && _queue.Count >= MaxQueueLength)
            {
                /**满队拒绝新任务并报溢出*/
                _report.BeginAttempt(task.TaskId);
                Log.Error("Queue", $"队列已满（{MaxQueueLength}），拒绝任务: {task.TaskId}", task.TaskId);
                _ = _report.ReportAsync(ReportEventType.PrintTaskResult, new PrintTaskReportData
                {
                    TaskId = task.TaskId,
                    Status = "failed",
                    FinalStatus = "failed",
                    ErrorCode = ErrorCode.QUEUE_OVERFLOW,
                    ErrorMsg = $"本地任务队列已满（最大 {MaxQueueLength} 条），任务被拒绝，请稍后重发"
                });
                return;
            }
            else
            {
                task.LocalState = TaskLocalState.Pending;
                if (!restored || task.EnqueuedAtUtc == null) task.EnqueuedAtUtc = DateTime.UtcNow;
                /**插同优先级末尾保持FIFO*/
                int index = _queue.FindIndex(t => PriorityRank(t) > PriorityRank(task));
                _queue.Insert(index < 0 ? _queue.Count : index, task);
                /**入队只写快照，不占用成功台账*/
                if (!restored && _running) PersistSnapshotSafe();
                if (_storageFault)
                {
                    _queue.Remove(task);
                    return;
                }
                _report.BeginAttempt(task.TaskId);
                if (!restored) WakeConsumerLocked();
            }
        }

        if (accepted)
        {
            Log.Info("Queue", $"任务入队: {task.TaskId} priority={task.PriorityKey}{(restored ? "（启动恢复）" : "")}", task.TaskId);
            if (!restored) InvokeSafe(() => TaskAccepted?.Invoke(task), nameof(TaskAccepted));
            RaiseQueueViewChanged();
        }
        else if (rejectReason == "duplicate")
        {
            /**重复任务只记日志不重报*/
            Log.Warn("Queue", $"未接收 taskId（重复或台账异常）: {task.TaskId}", task.TaskId);
        }
        else if (rejectReason == "invalid")
        {
            Log.Error("Queue", "任务缺少 taskId，直接丢弃");
        }

    }

    /**二值信号仅唤醒，不按任务计数*/
    private void WakeConsumerLocked()
    {
        if (_running && !_paused && !_blocked && _queue.Count != 0 && _signal?.CurrentCount == 0)
            _signal.Release();
    }

    private static int PriorityRank(CloudPrintTask t) => t.PriorityKey switch
    {
        "high" => 0,
        "low" => 2,
        _ => 1
    };

    /**串行消费，绝不并发打印*/
    private async Task ConsumeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _signal!.WaitAsync(ct);
                CloudPrintTask task;
                int maxAttempts;
                lock (_lock)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_paused || _blocked || _queue.Count == 0) continue;
                    task = _queue[0];
                    if (AlreadyProcessed(task.TaskId))
                    {
                        if (_storageFault) continue;
                        _queue.RemoveAt(0);
                        PersistSnapshotSafe();
                        WakeConsumerLocked();
                        continue;
                    }
                    _queue.RemoveAt(0);
                    task.LocalState = TaskLocalState.Executing;
                    maxAttempts = RuntimeCompat.Clamp(_config.Config.MaxPrintRetries, 0, MaxRetryLimit) + 1;
                    CurrentJob = new QueueJob(task, QueueStage.Preparing, 1, maxAttempts);
                    PersistSnapshotSafe();
                    if (_storageFault) continue;
                }

                TaskHistoryEntry? result = null;
                try
                {
                    InvokeSafe(() => CurrentTaskChanged?.Invoke(task), "CurrentTaskChanged");
                    RaiseQueueViewChanged();
                    result = await ExecuteTaskAsync(task, maxAttempts, ct);
                }
                finally
                {
                    lock (_lock)
                    {
                        /**退出未完成任务保留执行态*/
                        if (!_storageFault && ReferenceEquals(CurrentTask, task) && (result != null || !ct.IsCancellationRequested))
                        {
                            /**同一锁内移表，不留中间态*/
                            CurrentJob = null;
                            if (result != null) AddHistoryLocked(result);
                            PersistSnapshotSafe();
                            WakeConsumerLocked();
                        }
                    }
                    InvokeSafe(() => CurrentTaskChanged?.Invoke(CurrentTask), "CurrentTaskChanged");
                    RaiseQueueViewChanged();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                /**消费线程异常也不退出*/
                Log.Error("Queue", $"任务消费循环异常: {ex.Message}", ex: ex);
            }
        }
    }

    /**执行单任务，超时保护与重试*/
    private async Task<TaskHistoryEntry> ExecuteTaskAsync(CloudPrintTask task, int maxAttempts, CancellationToken ct)
    {
        int backoffSec = RuntimeCompat.Clamp(_config.Config.PrintRetryBackoffSeconds, 1, 300);
        int hardMinutes = RuntimeCompat.Clamp(_config.Config.PrintHardTimeoutMinutes, 5, 240);

        for (int attempt = 1; ; attempt++)
        {
            if (IsLocallyExpired(task))
            {
                Log.Warn("Queue", $"任务本地过期，丢弃: {task.TaskId}", task.TaskId);
                var expired = new PrintTaskReportData
                {
                    TaskId = task.TaskId,
                    Status = "failed",
                    FinalStatus = "failed",
                    ErrorCode = ErrorCode.TASK_EXPIRED,
                    ErrorMsg = task.ExpireAt.HasValue ? "已超过云端指定的有效期" : $"任务在本地队列超过 {MaxTaskAgeHours}h 未执行，已丢弃",
                    Attempt = attempt
                };
                await _report.ReportAsync(ReportEventType.PrintTaskResult, expired);
                return ToHistory(task, expired, attempt);
            }

            ct.ThrowIfCancellationRequested();
            var active = new QueueJob(task, QueueStage.Preparing, attempt, maxAttempts);
            if (attempt > 1) SetCurrentJob(active);
            /**驱动可能同步卡住，提前计时*/
            using var timers = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var hard = Task.Delay(TimeSpan.FromMinutes(hardMinutes), timers.Token);
            var exec = Task.Run(async () =>
            {
                // 即使等待方已超时，驱动迟到的成功也必须登记；不可因退出或强制恢复而漏记。
                lock (_lock)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_storageFault || AlreadyProcessed(task.TaskId))
                        throw new InvalidOperationException("去重检查未通过，停止执行");
                }
                var result = await _print.ProcessTaskAsync(task, active.Attempt, maxAttempts,
                    stage => SetCurrentJob(active with { Stage = stage }));
                if (result.Status == "success" && result.FinalStatus != "failed")
                {
                    lock (_lock) RegisterSubmission(task.TaskId);
                }
                return result;
            }, ct);
            var soft = Task.Delay(TaskExecutionTimeout, timers.Token);

            /**软超时10分钟：仅告警继续等*/
            if (await Task.WhenAny(exec, hard, soft) == soft && !ct.IsCancellationRequested && !hard.IsCompleted && !exec.IsCompleted)
            {
                Log.Error("Queue", $"任务执行超过 {TaskExecutionTimeout.TotalMinutes:F0} 分钟仍未结束，先上报 PRINT_TIMEOUT 告警并继续等待（不放弃串行不变量）: {task.TaskId}", task.TaskId);
                await _report.ReportAsync(ReportEventType.PrintTaskResult, new PrintTaskReportData
                {
                    TaskId = task.TaskId,
                    Status = "failed",
                    FinalStatus = "pending",
                    ErrorCode = ErrorCode.PRINT_TIMEOUT,
                    ErrorMsg = $"任务执行已超过 {TaskExecutionTimeout.TotalMinutes:F0} 分钟（告警）：客户端仍在等待该任务结束，未启动其他打印任务",
                    Attempt = attempt
                });
            }

            /**硬超时从本次尝试起算*/
            if (await Task.WhenAny(exec, hard) != exec && !exec.IsCompleted)
            {
                if (ct.IsCancellationRequested)
                {
                    // 退出时只做有限等待。未完成则保留执行中快照，不能继续启动下一项。
                    if (await Task.WhenAny(exec, Task.Delay(1000)) == exec)
                        return ToHistory(task, await exec, attempt);
                    lock (_lock) _hung.Add(task.TaskId);
                    _ = ObserveHungAsync(task.TaskId, exec);
                    ct.ThrowIfCancellationRequested();
                }
                Log.Error("Queue", $"任务硬超时（{hardMinutes} 分钟），判定打印驱动卡死，放弃等待并阻塞队列等待人工恢复: {task.TaskId}", task.TaskId);
                var hung = new PrintTaskReportData
                {
                    TaskId = task.TaskId,
                    Status = "failed",
                    FinalStatus = "failed",
                    ErrorCode = ErrorCode.PRINT_HUNG,
                    ErrorMsg = $"打印线程超过 {hardMinutes} 分钟未返回，判定驱动卡死（打印线程可能仍存活，请检查打印机与 Spooler 后在「任务队列」页强制恢复）",
                    Attempt = attempt
                };
                await _report.ReportAsync(ReportEventType.PrintTaskResult, hung);
                lock (_lock) _hung.Add(task.TaskId);
                _ = ObserveHungAsync(task.TaskId, exec);
                BlockQueue(task.TaskId);
                return ToHistory(task, hung, attempt);
            }

            timers.Cancel();
            var last = await exec;
            if (last.Status == "success" || !last.Retryable || attempt >= maxAttempts) return ToHistory(task, last, attempt);

            /**白名单错误自动重试*/
            int waitSec = backoffSec * attempt;
            Log.Warn("Queue", $"任务失败但属于可重试故障（{last.ErrorCode}），{waitSec}s 后进行第 {attempt + 1}/{maxAttempts} 次尝试: {task.TaskId}", task.TaskId);
            SetCurrentJob(active with
            {
                Stage = QueueStage.RetryDelay,
                RetryAtUtc = DateTime.UtcNow.AddSeconds(waitSec),
                LastError = string.IsNullOrWhiteSpace(last.ErrorMsg) ? last.ErrorCode : last.ErrorMsg
            });
            await Task.Delay(TimeSpan.FromSeconds(waitSec), ct);
        }
    }

    private void SetCurrentJob(QueueJob job)
    {
        lock (_lock)
        {
            /**迟到回调不得覆盖其他任务*/
            if (!_running || _blocked || !ReferenceEquals(CurrentTask, job.Task)) return;
            CurrentJob = job;
        }
        RaiseQueueViewChanged();
    }

    /**本地过期判定，优先云端期限*/
    private static bool IsLocallyExpired(CloudPrintTask task)
    {
        if (task.ExpireAt.HasValue) return task.ExpireAt.Value <= DateTime.UtcNow;
        if (task.EnqueuedAtUtc.HasValue)
            return (DateTime.UtcNow - task.EnqueuedAtUtc.Value).TotalHours > MaxTaskAgeHours;
        return false;
    }

    private static TaskHistoryEntry ToHistory(CloudPrintTask task, PrintTaskReportData r, int attempt) => new()
    {
        TaskId = r.TaskId,
        FileName = task.FileName,
        Status = r.Status,
        FinalStatus = r.FinalStatus,
        ErrorCode = r.ErrorCode,
        ErrorMsg = r.ErrorMsg,
        PrinterName = r.PrinterName,
        CostMs = r.PrintCostMs,
        Attempts = attempt,
        TotalPages = r.TotalPages,
        PrintedSheets = r.PrintedSheets
    };

    private void AddHistoryLocked(TaskHistoryEntry entry)
    {
        _history.Enqueue(entry);
        while (_history.Count > MaxHistory) _history.Dequeue();
    }

    private async Task ObserveHungAsync(string id, Task<PrintTaskReportData> exec)
    {
        try
        {
            await exec.ConfigureAwait(false);
        }
        catch (Exception ex) { Log.Error("Queue", "超时任务结束时异常", id, ex); }
        finally { lock (_lock) _hung.Remove(id); }
    }

    private bool AlreadyProcessed(string id)
    {
        try { return _ledger.Contains(id); }
        catch (Exception ex) { FailClosed(ex); return true; }
    }

    private void RegisterSubmission(string id)
    {
        try { _ledger.Add(id); }
        catch (Exception ex) { FailClosed(ex); }
    }

    private void FailClosed(Exception ex)
    {
        if (_storageFault) return;
        _storageFault = true;
        Log.Error("Queue", "任务数据库异常，已停止接单与打印；请核对作业、修复数据库后重启", ex: ex);
        BlockQueue(CurrentTask?.TaskId ?? "");
    }

    private void BlockQueue(string taskId)
    {
        _blockedTaskId = taskId;
        _blocked = true;
        RaiseQueueViewChanged();
        InvokeSafe(() => QueueBlocked?.Invoke(taskId), nameof(QueueBlocked));
    }

    /**事件异常只记日志不打断流转*/
    private static void InvokeSafe(Action handler, string what)
    {
        try { handler(); }
        catch (Exception ex) { Log.Warn("Queue", $"事件处理器 {what} 抛出异常（已忽略）: {ex.Message}"); }
    }

    /**落盘失败不抛，避免任务丢失*/
    private void PersistSnapshotSafe()
    {
        if (_storageFault) return;
        try { PersistSnapshot(); }
        catch (Exception ex) { FailClosed(ex); }
    }

    private void RaiseQueueViewChanged() => InvokeSafe(() => QueueViewChanged?.Invoke(), nameof(QueueViewChanged));


    /**取任务与历史，不改动队列*/
    public (List<QueueJob> Jobs, List<TaskHistoryEntry> History) GetQueueView()
    {
        lock (_lock)
        {
            var jobs = new List<QueueJob>(_queue.Count + 1);
            if (CurrentJob != null) jobs.Add(CurrentJob);
            jobs.AddRange(_queue.Select(t => new QueueJob(t)));
            return (jobs, _history.Reverse().ToList());
        }
    }

    /**未开始的可取消排队任务*/
    public List<CloudPrintTask> GetPendingSnapshot()
    {
        lock (_lock) { return _queue.ToList(); }
    }

    /**最近任务历史，最新在前*/
    public List<TaskHistoryEntry> GetHistory()
    {
        lock (_lock) { return _history.Reverse().ToList(); }
    }

    /**取消排队任务并上报已取消*/
    public bool CancelPending(string taskId)
    {
        if (string.IsNullOrEmpty(taskId)) return false;
        CloudPrintTask? removed;
        lock (_lock)
        {
            if (_storageFault) return false;
            removed = _queue.FirstOrDefault(t => string.Equals(t.TaskId, taskId, StringComparison.Ordinal));
            if (removed == null) return false;
            _queue.Remove(removed);
            PersistSnapshotSafe();
            if (_storageFault) return false;
            AddCancelledLocked(removed, "用户手动取消");
        }
        Log.Info("Queue", $"用户取消排队任务: {taskId}", taskId);
        RaiseQueueViewChanged();
        return true;
    }

    /**清空排队任务，不影响执行中*/
    public int ClearPending(IReadOnlyCollection<CloudPrintTask>? confirmed = null)
    {
        List<CloudPrintTask> removed;
        lock (_lock)
        {
            if (_storageFault) return 0;
            removed = _queue.Where(t => confirmed == null || confirmed.Contains(t)).ToList();
            if (removed.Count == 0) return 0;
            _queue.RemoveAll(removed.Contains);
            PersistSnapshotSafe();
            if (_storageFault) return 0;
            foreach (var t in removed) AddCancelledLocked(t, "用户清空队列时取消");
        }
        RaiseQueueViewChanged();
        return removed.Count;
    }

    private void AddCancelledLocked(CloudPrintTask task, string message)
    {
        var data = new PrintTaskReportData
        {
            TaskId = task.TaskId, Status = "failed", FinalStatus = "failed",
            ErrorCode = ErrorCode.TASK_CANCELLED, ErrorMsg = message
        };
        _ = _report.ReportAsync(ReportEventType.PrintTaskResult, data);
        AddHistoryLocked(ToHistory(task, data, 0));
    }

    /**暂停消费，已入队任务保留*/
    public void Pause()
    {
        lock (_lock)
        {
            if (_paused) return;
            _paused = true;
        }
        Log.Warn("Queue", "用户暂停任务消费（新任务仍会入队，但不打印）");
        RaiseQueueViewChanged();
    }

    /**恢复消费并唤醒队列*/
    public void Resume()
    {
        lock (_lock)
        {
            if (!_paused) return;
            _paused = false;
            WakeConsumerLocked();
        }
        Log.Info("Queue", "用户恢复任务消费");
        RaiseQueueViewChanged();
    }

    /**强制恢复，可能并发打印须确认*/
    public void ForceUnblock()
    {
        if (!_blocked || _storageFault) return;
        Log.Warn("Queue", $"用户强制恢复队列（原阻塞任务 {_blockedTaskId}）；若该任务仍卡在驱动中，可能产生并发打印，请检查打印机状态");
        lock (_lock)
        {
            if (_storageFault) return;
            _blocked = false;
            _blockedTaskId = "";
            WakeConsumerLocked();
        }
        RaiseQueueViewChanged();
    }

    /**清空去重台账，重发会再打印*/
    public void ClearTaskLedger()
    {
        lock (_lock)
        {
            if (_storageFault) return;
            try { _ledger.Clear(); }
            catch (Exception ex) { FailClosed(ex); return; }
            _report.ClearAttempts();
        }
        Log.Warn("Queue", "用户清空了持久化去重台账：之后收到的任务不再做历史去重判断");
        RaiseQueueViewChanged();
    }

    /**台账条目数，供诊断展示*/
    public int LedgerCount
    {
        get
        {
            lock (_lock)
            {
                if (_storageFault) return 0;
                try { return _ledger.Count; }
                catch (Exception ex) { FailClosed(ex); return 0; }
            }
        }
    }

    /**台账存储后端及阻塞提示*/
    public string LedgerBackend => !_storageFault && _ledger.UsingDatabase ? "SQLite 数据库" : "数据库不可用，已阻塞";

    /**持久化队列快照含执行中任务*/
    private void PersistSnapshot()
    {
        List<CloudPrintTask> snapshot;
        lock (_lock)
        {
            snapshot = _queue.Select(CloneTask).ToList();
            var current = CurrentTask;
            if (current != null) snapshot.Add(CloneTask(current));
            _pendingStore.Save(snapshot);
        }
    }

    private static CloudPrintTask CloneTask(CloudPrintTask t) => new()
    {
        TaskId = t.TaskId,
        FileDownloadUrl = t.FileDownloadUrl,
        FileName = t.FileName,
        FileHash = t.FileHash,
        ExpireAt = t.ExpireAt,
        Priority = t.Priority,
        TargetDevicePath = t.TargetDevicePath,
        TaskType = t.TaskType,
        PrintParam = t.PrintParam,
        Timestamp = t.Timestamp,
        LocalState = t.LocalState,
        EnqueuedAtUtc = t.EnqueuedAtUtc
    };

    /**队列快照供WS重连对齐*/
    public TaskSyncReportData BuildTaskSyncSnapshot()
    {
        var sync = new TaskSyncReportData();
        lock (_lock)
        {
            foreach (var t in _queue) sync.PendingTaskIds.Add(t.TaskId);
            if (CurrentTask != null)
            {
                sync.PendingTaskIds.Add(CurrentTask.TaskId);
                sync.ExecutingTaskIds.Add(CurrentTask.TaskId);
            }
        }
        return sync;
    }

    /**非法报文任务上报失败*/
    public Task ReportInvalidTaskAsync(string rawMessage, string taskId)
    {
        lock (_lock)
        {
            // 非法报文不能替正在执行或已成功的同 ID 任务占用终态。
            if (!string.IsNullOrEmpty(taskId) && (_storageFault || CurrentTask?.TaskId == taskId ||
                _queue.Any(t => t.TaskId == taskId) || _hung.Contains(taskId) || AlreadyProcessed(taskId)))
                return Task.CompletedTask;
            var data = new PrintTaskReportData
            {
                TaskId = string.IsNullOrEmpty(taskId) ? "unknown" : taskId,
                Status = "failed",
                FinalStatus = "failed",
                ErrorCode = ErrorCode.INNER_EXCEPTION,
                ErrorMsg = "报文格式非法"
            };
            return _report.ReportAsync(ReportEventType.PrintTaskResult, data);
        }
    }

    /**退出前持久化未处理任务*/
    public void Stop()
    {
        lock (_lock)
        {
            if (!_running) return;
            _running = false;
            _cts?.Cancel();
        }
        try { _loop?.Wait(1500); } catch { }   /**最多等1.5s，不阻塞退出*/
        lock (_lock)
        {
            PersistSnapshotSafe();
            CurrentJob = null;
            _queue.Clear();
        }
        Log.Info("Queue", "打印任务消费线程已停止");
    }

    public void Dispose()
    {
        Stop();
        _signal?.Dispose();
        _cts?.Dispose();
        _ledger.Dispose();
        GC.SuppressFinalize(this);
    }
}
