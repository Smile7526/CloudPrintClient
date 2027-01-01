using CloudPrintClient.Models;
using CloudPrintClient.Utils;

namespace CloudPrintClient.Services;

/**未处理任务快照，仅未提供库时使用JSON*/
public sealed class PendingTaskStore
{
    private readonly LocalDb? _db;
    private readonly object _lock = new();
    /**旧JSON快照路径，测试可注入*/
    private readonly string _legacyPath;

    /**共享数据库可空，空则回落JSON*/
    public PendingTaskStore(LocalDb? db, string? legacyJsonPath = null)
    {
        _db = db;
        _legacyPath = legacyJsonPath ?? (db == null || string.Equals(db.DbPath, AppPaths.DbFile, StringComparison.OrdinalIgnoreCase)
            ? AppPaths.PendingTasksFile : db.DbPath + ".pending.json");
    }

    /**是否走数据库，false为文件回落*/
    public bool UsingDatabase => _db != null;

    /**全量替换保存快照，仅未提供库时使用JSON*/
    public void Save(List<CloudPrintTask> tasks)
    {
        lock (_lock)
        {
            if (_db == null) { WriteFallback(tasks); return; }
            try
            {
                lock (_db.Sync)
                {
                    using var tx = _db.BeginTransaction();
                    using (var del = _db.Prepare("DELETE FROM pending_tasks;"))
                    {
                        del.Transaction = tx;
                        del.ExecuteNonQuery();
                    }
                    foreach (var t in tasks)
                    {
                        if (string.IsNullOrEmpty(t.TaskId)) continue;
                        using var cmd = _db.Prepare(
                            "INSERT OR REPLACE INTO pending_tasks(task_id, payload, priority, local_state, enqueued_utc, expire_utc) " +
                            "VALUES ($id, $p, $pri, $st, $enq, $exp);",
                            ("$id", t.TaskId),
                            ("$p", Json.Serialize(t)),
                            ("$pri", t.PriorityKey),
                            ("$st", t.LocalState.ToString()),
                            ("$enq", (t.EnqueuedAtUtc ?? DateTime.UtcNow).ToString("O")),
                            ("$exp", t.ExpireAt?.ToString("O")));
                        cmd.Transaction = tx;
                        cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
                /**提交后再删旧JSON，防覆盖新快照*/
                if (File.Exists(_legacyPath)) File.Delete(_legacyPath);
                Log.Debug("Queue", $"持久化任务快照（{tasks.Count} 条，含执行中标记）");
            }
            catch (Exception ex)
            {
                Log.Error("Queue", $"任务快照写库失败: {ex.Message}");
                throw;
            }
        }
    }

    /**读取未过期任务并清空，迁移旧JSON*/
    public List<CloudPrintTask> LoadAndClear()
    {
        lock (_lock)
        {
            var snapshot = LoadSnapshot();
            Clear();
            return snapshot.Where(t => !t.ExpireAt.HasValue || t.ExpireAt > DateTime.UtcNow).ToList();
        }
    }

    public List<CloudPrintTask> LoadSnapshot()
    {
        lock (_lock)
        {
            /**JSON仅失败/迁移时存在，空数组也有效*/
            if (File.Exists(_legacyPath))
            {
                try
                {
                    var fallback = Json.Deserialize<List<CloudPrintTask>>(File.ReadAllText(_legacyPath))
                        ?? throw new Newtonsoft.Json.JsonException("空快照");
                    var valid = fallback.Where(t => t != null && !string.IsNullOrWhiteSpace(t.TaskId)).ToList();
                    if (_db != null) Save(valid);
                    return valid;
                }
                catch (Newtonsoft.Json.JsonException ex)
                {
                    File.Move(_legacyPath, _legacyPath + ".corrupt-" + Guid.NewGuid().ToString("N"));
                    Log.Error("Queue", $"已隔离损坏的 JSON 快照，尝试从数据库恢复: {ex.Message}");
                }
            }
            if (_db == null) return new List<CloudPrintTask>();

            var result = new List<CloudPrintTask>();
            try
            {
                lock (_db.Sync)
                {
                    var raw = new List<CloudPrintTask>();
                    using (var cmd = _db.Prepare("SELECT payload FROM pending_tasks ORDER BY enqueued_utc, rowid;"))
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            try
                            {
                                var t = Json.Deserialize<CloudPrintTask>(reader.GetString(0));
                                if (t == null || string.IsNullOrWhiteSpace(t.TaskId)) throw new InvalidDataException("快照缺少 taskId");
                                raw.Add(t);
                            }
                            catch (Exception ex) { throw new InvalidDataException("任务快照条目解析失败", ex); }
                        }
                    }
                    /**过期任务仍交给消费循环报过期*/
                    result.AddRange(raw);
                }

                if (result.Count > 0)
                    Log.Info("Queue", $"启动恢复 {result.Count} 条未处理任务（其中执行中被中断 {result.Count(t => t.LocalState == TaskLocalState.Executing)} 条）");
            }
            catch (Exception ex)
            {
                Log.Error("Queue", $"任务快照读库失败: {ex.Message}");
                throw;
            }
            return result;
        }
    }

    /**清空快照，队列被用户清空时调用*/
    public void Clear() => Save(new List<CloudPrintTask>());

    /**快照条数，用于诊断展示*/
    public int Count()
    {
        lock (_lock)
        {
            if (_db == null) return LoadSnapshot().Count;
            try { lock (_db.Sync) return Convert.ToInt32(_db.Scalar("SELECT COUNT(*) FROM pending_tasks;")); }
            catch { return 0; }
        }
    }

    private void WriteFallback(List<CloudPrintTask> tasks)
    {
        var temp = _legacyPath + ".tmp";
        File.WriteAllText(temp, Json.SerializeIndented(tasks));
        if (File.Exists(_legacyPath)) File.Replace(temp, _legacyPath, null);
        else File.Move(temp, _legacyPath);
    }
}
