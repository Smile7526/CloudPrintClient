using Microsoft.Data.Sqlite;

namespace CloudPrintClient.Services;

/**SQLite入口，单连接三张运行表*/
public sealed class LocalDb : IDisposable
{
    /**当前schema版本号*/
    private const int SchemaVersion = 3;

    private readonly string _dbPath;
    private SqliteConnection? _conn;
    private bool _disposed;

    public string DbPath => _dbPath;

    /**所有store访问数据库须持此锁*/
    public object Sync { get; } = new();

    public LocalDb(string dbPath) => _dbPath = dbPath;

    /**打开建表，失败回滚，损坏时保留原库，禁止空库接单*/
    public void Open()
    {
        lock (Sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(LocalDb));
            if (_conn != null) return;
            try
            {
                OpenCore();
            }
            catch
            {
                /**回滚为未打开，便于下次重试*/
                try { _conn?.Dispose(); } catch { }
                _conn = null;

                throw;
            }
        }
    }

    private void OpenCore()
    {
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        _conn.Open();

        Exec("PRAGMA journal_mode=WAL;");
        Exec("PRAGMA synchronous=FULL;");
        Exec("PRAGMA busy_timeout=5000;");

        int from = Convert.ToInt32(Scalar("PRAGMA user_version;"));
        if (from > SchemaVersion) throw new InvalidDataException("数据库版本高于客户端版本");
        if (from >= 2)
        {
            // 不得将缺失的去重表或执行快照当作空表自动修复。
            Scalar("SELECT task_id, processed_utc FROM processed_tasks LIMIT 1;");
            Scalar("SELECT task_id, payload FROM pending_tasks LIMIT 1;");
        }
        CreateSchema();
        if (from < SchemaVersion)
        {
            // v2 入队即登记；仅对尚有快照的记录解除旧占位，其他历史保留到期。
            Exec("DELETE FROM processed_tasks WHERE task_id IN (SELECT task_id FROM pending_tasks);");
            Exec($"PRAGMA user_version={SchemaVersion};");
        }
    }

    public SqliteConnection Connection
    {
        get
        {
            lock (Sync) { if (_conn == null) Open(); }
            return _conn!;
        }
    }

    /**执行非查询语句，内部加锁*/
    public int Execute(string sql, params (string Name, object? Value)[] args)
    {
        lock (Sync)
        {
            using var cmd = Prepare(sql, args);
            return cmd.ExecuteNonQuery();
        }
    }

    /**执行标量查询，内部加锁*/
    public object? Scalar(string sql, params (string Name, object? Value)[] args)
    {
        lock (Sync)
        {
            using var cmd = Prepare(sql, args);
            var v = cmd.ExecuteScalar();
            return v is DBNull ? null : v;
        }
    }

    /**构造命令，调用方须持锁*/
    public SqliteCommand Prepare(string sql, params (string Name, object? Value)[] args)
    {
        var conn = Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    /**开始事务，调用方须持锁*/
    public SqliteTransaction BeginTransaction() => Connection.BeginTransaction();

    /**合并WAL回主库，退出时落盘*/
    public void Checkpoint()
    {
        try
        {
            lock (Sync)
            {
                if (_conn == null) return;
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                cmd.ExecuteNonQuery();
            }
        }
        catch { }
    }

    /**库文件总占用，含wal与shm*/
    public long FileSizeBytes()
    {
        long total = 0;
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try
            {
                var f = new FileInfo(_dbPath + suffix);
                if (f.Exists) total += f.Length;
            }
            catch { }
        }
        return total;
    }

    /**各表行数摘要，用于诊断展示*/
    public string DescribeTables()
    {
        try
        {
            lock (Sync)
            {
                if (_conn == null) return "（数据库未打开）";
                var parts = new List<string>();
                foreach (var table in new[] { "report_outbox", "pending_tasks", "processed_tasks" })
                {
                    try { parts.Add($"{table}={Scalar($"SELECT COUNT(*) FROM {table};")}"); }
                    catch { parts.Add($"{table}=?"); }
                }
                return string.Join(", ", parts) + $"；文件 {FileSizeBytes() / 1024.0:F1} KB";
            }
        }
        catch { return "（读取失败）"; }
    }

    /**建表*/

    private void CreateSchema()
    {
        /**事件上报outbox表*/
        Exec("""
            CREATE TABLE IF NOT EXISTS report_outbox (
                id               INTEGER PRIMARY KEY AUTOINCREMENT,
                event_type       TEXT    NOT NULL,
                payload          TEXT    NOT NULL,
                attempts         INTEGER NOT NULL DEFAULT 0,
                created_utc      TEXT    NOT NULL,
                next_attempt_utc TEXT    NOT NULL
            );
            """);
        Exec("CREATE INDEX IF NOT EXISTS ix_report_outbox_due ON report_outbox(next_attempt_utc);");
        Exec("CREATE INDEX IF NOT EXISTS ix_report_outbox_created ON report_outbox(created_utc);");

        /**未处理任务表，payload存JSON*/
        Exec("""
            CREATE TABLE IF NOT EXISTS pending_tasks (
                task_id       TEXT    PRIMARY KEY,
                payload       TEXT    NOT NULL,
                priority      TEXT    NOT NULL DEFAULT 'normal',
                local_state   TEXT    NOT NULL DEFAULT 'Pending',
                enqueued_utc  TEXT    NOT NULL,
                expire_utc    TEXT
            );
            """);
        Exec("CREATE INDEX IF NOT EXISTS ix_pending_tasks_enqueued ON pending_tasks(enqueued_utc);");

        /**去重台账表，主键保证taskId唯一*/
        Exec("""
            CREATE TABLE IF NOT EXISTS processed_tasks (
                task_id       TEXT PRIMARY KEY,
                processed_utc TEXT NOT NULL
            );
            """);
        Exec("CREATE INDEX IF NOT EXISTS ix_processed_tasks_time ON processed_tasks(processed_utc);");
    }

    private void Exec(string sql)
    {
        using var cmd = _conn!.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        lock (Sync)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_conn != null)
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    cmd.ExecuteNonQuery();
                }
            }
            catch { }
            try { _conn?.Dispose(); } catch { }
            _conn = null;
            GC.SuppressFinalize(this);
        }
    }
}
