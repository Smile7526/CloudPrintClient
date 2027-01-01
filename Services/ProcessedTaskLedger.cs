using CloudPrintClient.Utils;

namespace CloudPrintClient.Services;

/**仅记录已成功提交的任务；持久化错误交由队列阻断*/
public class ProcessedTaskLedger : IDisposable
{
    private readonly object _lock = new();
    private readonly LocalDb? _db;
    private readonly int _ttlHours;
    private readonly int _capacity;
    private bool _legacyMigrated;
    /**旧JSON台账路径，测试可注入*/
    private readonly string _legacyPath;
    /**仅生产库或显式注入时才迁移*/
    private readonly bool _migrateLegacy;

    /**ttl、容量、库与旧路径参数*/
    public ProcessedTaskLedger(int ttlHours, int capacity, LocalDb? db = null, string? legacyJsonPath = null)
    {
        _ttlHours = RuntimeCompat.Clamp(ttlHours, 1, 24 * 30);
        /**容量下界为10，避免小容量失效*/
        _capacity = RuntimeCompat.Clamp(capacity, 10, 1_000_000);
        _db = db;
        _legacyPath = string.IsNullOrWhiteSpace(legacyJsonPath) ? AppPaths.ProcessedTasksFile : legacyJsonPath!;
        /**仅生产库路径才迁移，避免误动数据*/
        _migrateLegacy = db != null &&
            (legacyJsonPath != null || string.Equals(db.DbPath, AppPaths.DbFile, StringComparison.OrdinalIgnoreCase));
    }

    private LocalDb Database => _db ?? throw new InvalidOperationException("未提供去重数据库");
    public bool UsingDatabase => _db != null;
    private string Deadline => DateTime.UtcNow.AddHours(-_ttlHours).ToString("O");

    public int Count
    {
        get
        {
            lock (_lock)
            lock (Database.Sync)
                return Convert.ToInt32(Database.Scalar("SELECT COUNT(*) FROM processed_tasks WHERE processed_utc >= $d;", ("$d", Deadline)));
        }
    }

    public void Load()
    {
        lock (_lock)
        lock (Database.Sync)
        {
            MigrateLegacyLocked();
            PruneLocked();
        }
    }

    public bool Contains(string taskId)
    {
        lock (_lock)
        lock (Database.Sync)
            return Database.Scalar("SELECT 1 FROM processed_tasks WHERE task_id=$id AND processed_utc >= $d;",
                ("$id", taskId), ("$d", Deadline)) != null;
    }

    public bool Add(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId)) throw new ArgumentException(nameof(taskId));
        lock (_lock)
        lock (Database.Sync)
        {
            if (Contains(taskId)) return false;
            if (Database.Execute("INSERT OR REPLACE INTO processed_tasks(task_id, processed_utc) VALUES ($id, $t);",
                ("$id", taskId), ("$t", DateTime.UtcNow.ToString("O"))) != 1)
                throw new IOException("去重台账写入未生效");
            PruneLocked();
            return true;
        }
    }

    public void Clear()
    {
        lock (_lock)
        lock (Database.Sync) Database.Execute("DELETE FROM processed_tasks;");
    }

    // 每次写入均已提交；WAL 检查点由 LocalDb 关闭时处理。
    public void Dispose() { }

    /**按TTL与容量淘汰，须持两把锁*/
    private void PruneLocked()
    {
        var deadline = DateTime.UtcNow.AddHours(-_ttlHours).ToString("O");
        _db!.Execute("DELETE FROM processed_tasks WHERE processed_utc < $d;", ("$d", deadline));

        int remaining = Convert.ToInt32(_db.Scalar("SELECT COUNT(*) FROM processed_tasks;"));
        if (remaining <= _capacity) return;

        /**超容量按登记时间淘汰最旧条目*/
        _db.Execute(
            "DELETE FROM processed_tasks WHERE task_id IN (" +
            "  SELECT task_id FROM processed_tasks ORDER BY processed_utc ASC, rowid ASC LIMIT $n);",
            ("$n", remaining - _capacity));
    }

    /**一次性迁移旧JSON台账，成功即删*/
    private void MigrateLegacyLocked()
    {
        if (_legacyMigrated || _db == null || !_migrateLegacy) return;

        if (!File.Exists(_legacyPath)) return;
        try
        {
            var list = Json.Deserialize<List<LegacyLedgerEntry>>(File.ReadAllText(_legacyPath)) ?? throw new InvalidDataException("旧台账为空或不可解析");
            int n = 0;
            lock (_db.Sync)
            {
                using var tx = _db.BeginTransaction();
                foreach (var e in list)
                {
                    if (string.IsNullOrEmpty(e.TaskId)) continue;
                    using var cmd = _db.Prepare(
                        "INSERT OR IGNORE INTO processed_tasks(task_id, processed_utc) VALUES ($id, $t);",
                        ("$id", e.TaskId),
                        ("$t", (e.ProcessedAtUtc == default ? DateTime.UtcNow : e.ProcessedAtUtc).ToString("O")));
                    cmd.Transaction = tx;
                    n += cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            File.Delete(_legacyPath);
            _legacyMigrated = true;
            Log.Warn("Ledger", $"已迁移 processed_tasks.json → 数据库：导入 {n} 条去重记录，原文件已删除（{_legacyPath}）");
        }
        catch (Exception ex)
        {
            Log.Error("Ledger", $"迁移 processed_tasks.json 失败（保留原文件，下次启动重试）: {ex.Message}");
            throw;
        }
    }

    /**旧JSON台账结构，仅用于迁移*/
    private class LegacyLedgerEntry
    {
        public string TaskId { get; set; } = "";
        public DateTime ProcessedAtUtc { get; set; }
    }

}
