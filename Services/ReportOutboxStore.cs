using Microsoft.Data.Sqlite;
using CloudPrintClient.Models;

namespace CloudPrintClient.Services;

/**outbox中一条待投递事件*/
public sealed class OutboxEntry
{
    public long Id { get; set; }
    public string EventType { get; set; } = "";
    public string Json { get; set; } = "";
    public int Attempts { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime NextAttemptUtc { get; set; }
}

/**事件上报outbox，单条提交即落盘*/
public sealed class ReportOutboxStore : IDisposable
{
    private const string TableName = "report_outbox";

    private readonly LocalDb _db;

    public string DbPath => _db.DbPath;

    /**共享本地数据库，表由LocalDb创建*/
    public ReportOutboxStore(LocalDb db) => _db = db;

    /**确保数据库已打开并建表，幂等*/
    public void Open() => _db.Open();

    /**写入待投递事件，返回主键并即时落盘*/
    public long Enqueue(string json, ReportEventType eventType, DateTime createdUtc, int attempts = 0)
    {
        lock (_db.Sync)
        {
            using var cmd = Prepare(
                $"INSERT INTO {TableName}(event_type, payload, attempts, created_utc, next_attempt_utc) " +
                "VALUES ($t, $p, $a, $c, $n); SELECT last_insert_rowid();");
            cmd.Parameters.AddWithValue("$t", eventType.ToString());
            cmd.Parameters.AddWithValue("$p", json);
            cmd.Parameters.AddWithValue("$a", attempts);
            cmd.Parameters.AddWithValue("$c", Iso(createdUtc));
            cmd.Parameters.AddWithValue("$n", Iso(DateTime.UtcNow));
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    /**取已到期事件，按入队顺序返回*/
    public List<OutboxEntry> GetDue(int limit = 200)
    {
        lock (_db.Sync)
        {
            using var cmd = Prepare(
                $"SELECT id, event_type, payload, attempts, created_utc, next_attempt_utc FROM {TableName} " +
                "WHERE next_attempt_utc <= $now ORDER BY id LIMIT $limit;");
            cmd.Parameters.AddWithValue("$now", Iso(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("$limit", limit);
            return Read(cmd);
        }
    }

    /**取全部事件供UI查看积压*/
    public List<OutboxEntry> Snapshot(int limit = 1000)
    {
        lock (_db.Sync)
        {
            using var cmd = Prepare(
                $"SELECT id, event_type, payload, attempts, created_utc, next_attempt_utc FROM {TableName} " +
                "ORDER BY id LIMIT $limit;");
            cmd.Parameters.AddWithValue("$limit", limit);
            return Read(cmd);
        }
    }

    /**投递失败，更新尝试次数与下次时间*/
    public void MarkFailure(long id, int attempts, DateTime nextAttemptUtc)
    {
        lock (_db.Sync)
        {
            using var cmd = Prepare($"UPDATE {TableName} SET attempts=$a, next_attempt_utc=$n WHERE id=$id;");
            cmd.Parameters.AddWithValue("$a", attempts);
            cmd.Parameters.AddWithValue("$n", Iso(nextAttemptUtc));
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    /**投递成功，删除该行*/
    public void Delete(long id)
    {
        lock (_db.Sync)
        {
            using var cmd = Prepare($"DELETE FROM {TableName} WHERE id=$id;");
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    /**删除创建早于截止时间的事件*/
    public int DeleteCreatedBefore(DateTime cutoffUtc)
    {
        lock (_db.Sync)
        {
            using var cmd = Prepare($"DELETE FROM {TableName} WHERE created_utc < $c;");
            cmd.Parameters.AddWithValue("$c", Iso(cutoffUtc));
            return cmd.ExecuteNonQuery();
        }
    }

    /**优先淘汰最旧非打印结果事件*/
    public int DeleteOldestNonCritical(int count)
    {
        if (count <= 0) return 0;
        lock (_db.Sync)
        {
            using var cmd = Prepare(
                $"DELETE FROM {TableName} WHERE id IN (SELECT id FROM {TableName} " +
                "WHERE event_type <> 'PrintTaskResult' ORDER BY id LIMIT $n);");
            cmd.Parameters.AddWithValue("$n", count);
            return cmd.ExecuteNonQuery();
        }
    }

    /**全是打印结果时淘汰最旧事件*/
    public int DeleteOldest(int count)
    {
        if (count <= 0) return 0;
        lock (_db.Sync)
        {
            using var cmd = Prepare(
                $"DELETE FROM {TableName} WHERE id IN (SELECT id FROM {TableName} ORDER BY id LIMIT $n);");
            cmd.Parameters.AddWithValue("$n", count);
            return cmd.ExecuteNonQuery();
        }
    }

    /**待投递事件总数，供状态展示*/
    public int Count()
    {
        lock (_db.Sync)
        {
            using var cmd = Prepare($"SELECT COUNT(*) FROM {TableName};");
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }

    /**清空全部事件，供用户手动清理*/
    public int ClearAll()
    {
        lock (_db.Sync)
        {
            using var cmd = Prepare($"DELETE FROM {TableName};");
            return cmd.ExecuteNonQuery();
        }
    }

    /**从旧JSON批量导入，返回导入数*/
    public int Import(IEnumerable<OutboxEntry> entries)
    {
        lock (_db.Sync)
        {
            using var tx = _db.BeginTransaction();
            int n = 0;
            foreach (var e in entries)
            {
                using var cmd = Prepare(
                    $"INSERT INTO {TableName}(event_type, payload, attempts, created_utc, next_attempt_utc) " +
                    "VALUES ($t, $p, $a, $c, $n);");
                cmd.Transaction = tx;
                cmd.Parameters.AddWithValue("$t", e.EventType);
                cmd.Parameters.AddWithValue("$p", e.Json);
                cmd.Parameters.AddWithValue("$a", e.Attempts);
                cmd.Parameters.AddWithValue("$c", Iso(e.CreatedUtc));
                cmd.Parameters.AddWithValue("$n", Iso(e.NextAttemptUtc));
                n += cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return n;
        }
    }

    /**库文件占用，含db/wal/shm*/
    public long FileSizeBytes() => _db.FileSizeBytes();

    /**内部实现*/

    private static string Iso(DateTime utc) => utc.ToString("O");

    private static DateTime ParseIso(string s)
        => DateTime.TryParse(s, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt) ? dt : DateTime.UtcNow;

    private SqliteCommand Prepare(string sql) => _db.Prepare(sql);

    private static List<OutboxEntry> Read(SqliteCommand cmd)
    {
        var list = new List<OutboxEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new OutboxEntry
            {
                Id = reader.GetInt64(0),
                EventType = reader.GetString(1),
                Json = reader.GetString(2),
                Attempts = reader.GetInt32(3),
                CreatedUtc = ParseIso(reader.GetString(4)),
                NextAttemptUtc = ParseIso(reader.GetString(5))
            });
        }
        return list;
    }

    /**连接由LocalDb持有，此处不释放*/
    public void Dispose() => GC.SuppressFinalize(this);
}
